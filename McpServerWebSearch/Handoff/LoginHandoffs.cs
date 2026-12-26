using System.Collections.Concurrent;
using System.Security.Cryptography;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Browser;
using Mcp.Hosting;
using McpServerWebSearch.Settings;
using Microsoft.Extensions.Logging;

namespace McpServerWebSearch.Handoff;

// The live handoffs of this process. A handoff is a tab the person is given — one of their own to log in on, or
// a page the agent had open (Page) — the conversation that asked for it, and the one-time link that opens its
// view. The link has to be
// claimed within its lifetime; once claimed the view lives for its own, and either running out
// closes the tab and leaves nothing behind. All of it is in memory, beside the tab it names: a
// restart closes the tab, and a ticket that outlived one refuses rather than opening a blank view.
public sealed class LoginHandoffs(
    IHandoffBrowser browser,
    OneTimeLinks links,
    ChannelNotificationEmitter wakes,
    PersonLogins logins,
    HandoffConfiguration settings,
    TimeProvider time,
    ILogger<LoginHandoffs> logger) : ILoginHandoffs
{
    public const string TicketKind = "handoff";

    private readonly ConcurrentDictionary<string, LiveHandoff> _live = new();

    // A page of a browse session's in the person's hands: what they were asked to do on it, and whether it is
    // open in their own context.
    public sealed record HandedOver(string SessionId, string What, bool AsPerson);

    public sealed class LiveHandoff(
        string id, string person, ConversationContext context, string url, string token, HandoffLease? lease,
        string? delegation = null, HandedOver? page = null)
    {
        public string Id { get; } = id;
        public string Person { get; } = person;

        // The whole context of the turn that asked: the wake goes back to its conversation and
        // reply target, the satellite address included.
        public ConversationContext Context { get; } = context;

        // The agent's delegation for this handoff, as the asking call carried it: what lets each wake
        // act for the person. Null when the call carried none, and the wakes then act for nobody.
        public string? Delegation { get; } = delegation;
        public string Url { get; } = url;
        public string Token { get; } = token;

        // Null for a login.
        public HandedOver? Page { get; } = page;

        // The handoff's hold on the person's logins; every way out of the handoff settles it, and
        // only the first settle counts. A page handed over has none: nothing is being logged in to, and a
        // save keeps only the logins the person already has.
        internal HandoffLease? Lease { get; } = lease;
        internal string? ViewKey { get; set; }
        internal ITimer? Expiry { get; set; }
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(settings.PublicBaseUrl);

    public int LinkMinutes => settings.TicketMinutes;

    public async Task<string> BeginAsync(
        Account account, ConversationContext context, string url, bool inChatClient, string? delegation, CancellationToken ct)
    {
        var person = account.UserId;
        // Taken before the tab opens: the login page's own requests must not arm a save of a
        // login nobody has finished.
        var lease = await logins.BeginHandoffAsync(person, url, ct);
        string id;
        try
        {
            id = await browser.OpenHandoffAsync(person, url, ct);
        }
        catch
        {
            await lease.AbandonAsync([], CancellationToken.None);
            throw;
        }

        return await StartAsync(account, token => new LiveHandoff(id, person, context, url, token, lease, delegation),
            id, lease, inChatClient);
    }

    public async Task<string?> HandOverAsync(
        Account account, ConversationContext context, string sessionId, string url, string what, bool inChatClient,
        string? delegation, CancellationToken ct)
    {
        // Asked again for the same page, by where it was opened or where they have got to on it: the link they lost,
        // or a view they left. The new one is theirs instead.
        foreach (var earlier in _live.Values.Where(h =>
                     h.Page?.SessionId == sessionId && (h.Url == url || browser.HandoffUrls(h.Id).Contains(url))))
        {
            await ExpireAsync(earlier.Id);
        }

        if (await browser.HandOverPageAsync(sessionId, account.UserId, url, ct) is not var (id, asPerson))
        {
            return null;
        }

        return await StartAsync(account,
            token => new LiveHandoff(id, account.UserId, context, url, token, lease: null, delegation,
                new HandedOver(sessionId, what, asPerson)),
            id, lease: null, inChatClient);
    }

    private async Task<string> StartAsync(
        Account account, Func<string, LiveHandoff> make, string id, HandoffLease? lease, bool inChatClient)
    {
        string token;
        try
        {
            token = await links.MintAsync(new OneTimeLinks.Ticket(TicketKind, id), TicketLifetime);
        }
        catch
        {
            // No link, no handoff: the tab nobody can reach goes with it, or back.
            try
            {
                await AbandonAsync(id, lease);
            }
            finally
            {
                await browser.CloseHandoffAsync(id);
            }

            throw;
        }

        var handoff = make(token);
        _live[id] = handoff;
        handoff.Expiry = time.CreateTimer(_ => _ = ExpireAsync(id), null, TicketLifetime, Timeout.InfiniteTimeSpan);

        var link = BrowseLinks.For(settings, account.TenantId, BrowseLinks.Handoff, token);
        if (inChatClient)
        {
            await wakes.EmitAsync(LoginWake.LinkInChatClient(handoff, link, LinkMinutes, time.GetUtcNow()));
        }

        return link;
    }

    private Task AbandonAsync(string id, HandoffLease? lease) =>
        lease?.AbandonAsync(browser.HandoffVisitedHosts(id), CancellationToken.None) ?? Task.CompletedTask;

    // Refused, as PersonLogins refuses it for a login under way, while they are on a page of their own context:
    // it is made again without the login, which closes the page under them.
    public Task<bool> ForgetLoginAsync(string person, string site) =>
        _live.Values.Any(h => h.Person == person && h.Page is { AsPerson: true })
            ? Task.FromResult(false)
            : logins.ForgetAsync(person, site);

    // Whether the link's page is one the agent had open, which reads otherwise than a login's.
    public bool IsHandedPage(string token) => _live.Values.Any(h => h.Token == token && h.Page is not null);

    public Task<bool> IsLinkLiveAsync(string token) => links.IsLiveAsync(token);

    // Spends the link and binds the view to a key only the claiming browser holds. Null when the
    // link was spent, ran out, or names a tab this process no longer has.
    public async Task<(LiveHandoff Handoff, string ViewKey)?> ClaimAsync(string token)
    {
        if (await links.ClaimAsync(token, TicketKind) is not { } ticket
            || !_live.TryGetValue(ticket.Id, out var handoff)
            || !browser.IsHandoffOpen(ticket.Id))
        {
            return null;
        }

        var viewKey = BrowseLinks.NewViewKey();
        handoff.ViewKey = viewKey;
        handoff.Expiry?.Change(ViewLifetime, Timeout.InfiniteTimeSpan);
        return (handoff, viewKey);
    }

    public LiveHandoff? ByViewKey(string? viewKey) =>
        viewKey is null ? null : _live.Values.FirstOrDefault(h => h.ViewKey is { } key && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(key), System.Text.Encoding.ASCII.GetBytes(viewKey)));

    public bool IsOpen(LiveHandoff handoff) => _live.ContainsKey(handoff.Id) && browser.IsHandoffOpen(handoff.Id);

    public bool CanRemember => logins.CanRemember;

    // The person pressed Done: the login now lives in their context — remembered, or only until
    // the browser restarts — the tab is closed, or given back where it was the agent's, and the agent is
    // woken where it was asked.
    public async Task<bool> CompleteAsync(LiveHandoff handoff, bool remember)
    {
        if (!_live.TryRemove(handoff.Id, out _))
        {
            return false;
        }

        handoff.Expiry?.Dispose();
        // The tab died under the view — the browser restarted — so there is no login to keep and
        // nothing to wake the agent about.
        if (!browser.IsHandoffOpen(handoff.Id))
        {
            if (handoff.Lease is { } lost)
            {
                await lost.AbandonAsync([]);
            }

            return false;
        }

        // Read before the close, which forgets the handoff and the hosts with it. Saved before the
        // close too: the export reads a page's storage from the page while it is open, and an origin
        // with no page left is read by opening a fresh one there, which in Firefox may not yet see what
        // the page just closed wrote — a remembered login came back with its cookie and without its
        // localStorage, once under the full suite.
        var hosts = browser.HandoffVisitedHosts(handoff.Id);
        try
        {
            if (handoff.Lease is { } lease)
            {
                await lease.CompleteAsync(hosts, remember);
            }
        }
        catch (Exception ex)
        {
            // The login is in the person's context either way; only its surviving a restart is lost.
            logger.LogWarning(ex, "Saving the login {Person} handed off failed", handoff.Person);
        }

        await browser.CloseHandoffAsync(handoff.Id, finished: true);

        await wakes.EmitAsync(LoginWake.Compose(handoff, time.GetUtcNow()));
        return true;
    }

    // Abandoned or out of time: the tab goes (a handed page, back to its session), the link goes, and nothing
    // is emitted. Whatever the
    // person half did there stays in their context only until the browser restarts — no save
    // carries a login nobody finished.
    private async Task ExpireAsync(string id)
    {
        if (!_live.TryRemove(id, out var handoff))
        {
            return;
        }

        handoff.Expiry?.Dispose();
        try
        {
            await AbandonAsync(id, handoff.Lease);
            await links.RevokeAsync(handoff.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Settling an expired handoff failed");
        }

        // Whatever failed before it: a link that outlived its handoff opens nothing, but a page never given
        // back would refuse the agent for as long as its session lives.
        try
        {
            await browser.CloseHandoffAsync(id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Closing an expired handoff's tab failed");
        }
    }

    private TimeSpan TicketLifetime => TimeSpan.FromMinutes(settings.TicketMinutes);

    private TimeSpan ViewLifetime => TimeSpan.FromMinutes(settings.ViewMinutes);
}
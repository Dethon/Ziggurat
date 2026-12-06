using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Security;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

// Reaching the hub is not being somebody. A connection is the person the proxy's session check
// named in the assertion it signed and copied onto the request — verified against the accounts
// service's keys and held to the chat hub's channel — kept here as it arrives. The three plain
// headers beside it are never read: anything on the compose network could write them. One that
// arrives without a believable assertion did not come through the check, and is closed with the
// reason before it can call anything. Nothing the browser says afterwards changes who it is, and the
// assertion is not asked again as it ages: who the connection is was settled when it arrived.
//
// Every invocation is held to the same rule here as well, in front of every method rather than at
// the top of each, so no method ever runs for a connection the check did not name — whatever a
// future change to connecting does — and a method added to the hub needs nothing to be covered.
internal sealed class SignedInConnectionFilter(
    AssertionVerifier assertions,
    ISessionAccounts sessions,
    AccountConnections connections,
    SessionConnections sessionConnections,
    ILogger<SignedInConnectionFilter> logger) : IHubFilter
{
    private const string NotSignedInError = "This connection is not signed in.";

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var headers = context.Context.GetHttpContext()?.Request.Headers ?? new HeaderDictionary();
        if (await assertions.AdmitAsync(headers, ChannelIds.SignalR, null, context.Context.ConnectionAborted)
            is not AppAdmission.Admitted { Person: var account })
        {
            throw new HubException(NotSignedInError);
        }

        context.Context.Items[ChatHub.AccountItem] = account;
        // A question offered to this person reaches them on every connection they hold, whatever
        // space it is in, and with none held goes to their devices instead.
        await context.Hub.Groups.AddToGroupAsync(
            context.Context.ConnectionId, TopicAudience.Account(account.UserId), context.Context.ConnectionAborted);
        await context.Hub.Groups.AddToGroupAsync(
            context.Context.ConnectionId, TopicAudience.Household(account.TenantId), context.Context.ConnectionAborted);

        // Asked only once the connection is in its household's group. What it may see is what its assertion
        // said, and it learns that changed from an announcement to that group: asked before joining, a
        // change announced meanwhile reached nobody here, and the page kept a connection signed before it
        // (a member whose WebChat was just turned off stayed in the chat). Joined first, a change is either
        // announced to it or already in this answer.
        var session = await SessionOfAsync(account, context.Context.ConnectionAborted);
        context.Context.Items[ChatHub.DisplayNameItem] = session.Answer?.DisplayName;
        await next(context);
        connections.Opened(account.UserId);
        sessionConnections.Opened(context.Context, account);

        if (await IsOutOfDateAsync(account, session, context.Context.ConnectionAborted))
        {
            await context.Hub.Clients.Caller.SendAsync(
                "OnAccessChanged", new AccessChangedNotification(), context.Context.ConnectionAborted);
        }
    }

    // Whether the person's session no longer says what the connection's assertion did: gone or not let
    // into the chat any more, its household suspended, or its roles others than the ones signed (seeing
    // all conversations is one). The page is told as an announcement would have told it, and opens a fresh
    // connection, which the session check signs as things are or refuses. A session that could not be
    // read decides nothing: an outage is not a change, and a page told so on every connection would renew
    // for as long as it lasted.
    private async Task<bool> IsOutOfDateAsync(ForwardedAccount account, SessionRead session, CancellationToken ct)
    {
        if (!session.WasRead)
        {
            return false;
        }

        if (session.Answer is not { HouseholdSuspended: false } answer)
        {
            return true;
        }

        return await assertions.VerifyAsync(answer.Assertion, ChannelIds.SignalR, ct) is { } now
               && !now.Roles.ToHashSet().SetEquals(account.Roles);
    }

    private readonly record struct SessionRead(bool WasRead, ResolvedAccount? Answer);

    public Task OnDisconnectedAsync(
        HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        if (context.Context.Items.TryGetValue(ChatHub.AccountItem, out var item) && item is ForwardedAccount account)
        {
            connections.Closed(account.UserId);
            sessionConnections.Closed(context.Context.ConnectionId);
        }

        return next(context, exception);
    }

    public ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next) =>
        invocationContext.Context.Items.ContainsKey(ChatHub.AccountItem)
            ? next(invocationContext)
            : throw new HubException(NotSignedInError);

    // Asked once per connection, because a turn's sender is the name and the name does not change
    // mid-connection often enough to ask on every message — of the session the assertion named, the
    // one way the accounts service answers the chat hub's person. The assertion already said who this
    // is, so a name the service could not give is never a reason to refuse the person: their turns go
    // out under the account's id instead (and a session gone by now refuses each turn anyway).
    private async Task<SessionRead> SessionOfAsync(ForwardedAccount account, CancellationToken ct)
    {
        if (account.SessionId is not { } sessionId)
        {
            return default;
        }

        try
        {
            return new SessionRead(true, await sessions.SessionAsync(account.UserId, sessionId, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the session of account {UserId}; its turns carry the id", account.UserId);
            return default;
        }
    }
}
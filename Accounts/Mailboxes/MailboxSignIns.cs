using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Accounts.Admin;
using Accounts.Configuration;
using Accounts.OAuth;
using Accounts.Settings;
using Accounts.Store;
using Domain.DTOs.Mail;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Mailboxes;

// Why a mailbox was not linked, in words for the person; nothing was changed. ReturnUrl is the way back their
// attempt began with, where it is known which attempt that was.
public sealed class MailboxNotLinkedException(string message, string? returnUrl = null) : Exception(message)
{
    public string? ReturnUrl { get; } = returnUrl;
}

// The mailbox's provider could not be asked, or its sign-in not opened, so whether it still works is not known.
public sealed class MailboxUnavailableException(string message) : Exception(message);

// Every person's linked mailboxes: signed in to by the person, kept signed in here, and lent to the mail server
// one short-lived access token at a time. The refresh token never leaves this service.
//
// Everything that changes one person's mailboxes takes its turn: a refresh replaces the refresh token, and one
// that ran beside another, or beside the person unlinking, would store what the other had just replaced.
public sealed class MailboxSignIns(
    IDbContextFactory<AccountsDbContext> contexts, HouseholdDataKeys dataKeys, OutlookClient outlook, OneChangeAtATime changes,
    AccountsSettings settings, AccountsClock clock, ILogger<MailboxSignIns> logger)
{
    // One attempt per person, the newest; a restart forgets them, and the person starts again.
    private readonly ConcurrentDictionary<string, Attempt> _attempts = new(StringComparer.Ordinal);

    public bool IsOffered => settings.Outlook.IsRegistered;

    public async Task<IReadOnlyList<Mailbox>> OfPersonAsync(string userId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Mailboxes.AsNoTracking().Where(m => m.UserId == userId).OrderBy(m => m.LinkedAt).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<LinkedMailbox>> AllAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Mailboxes.AsNoTracking()
            .OrderBy(m => m.LinkedAt)
            .Select(m => new LinkedMailbox(
                m.Id, m.TenantId, m.UserId, m.Provider, m.Address, m.SignIn == null,
                db.Users.Any(u => u.Id == m.UserId && u.DisabledAt != null)
                || db.Tenants.Any(t => t.Id == m.TenantId && t.SuspendedAt != null)))
            .ToListAsync(ct);
    }

    // The Microsoft page the person continues on, which sends them back to `redirectUri`.
    public string Start(string userId, string redirectUri, string? returnUrl)
    {
        // Before anybody is sent to Microsoft, since what comes back could not be kept.
        if (dataKeys.MasterKeyId is null)
        {
            throw new MailboxNotLinkedException(
                "This deployment has no master key to keep a sign-in under: its operator has to set one first.", returnUrl);
        }

        var attempt = new Attempt(
            OAuthProvider.Secret(), OAuthProvider.Secret(), OAuthProvider.Secret(), redirectUri, returnUrl,
            clock.Time.GetUtcNow() + settings.Outlook.SignInLifetime);
        _attempts[userId] = attempt;
        return outlook.AuthorizeUrl(redirectUri, attempt.State, attempt.Nonce, attempt.Verifier);
    }

    // Microsoft's answer, as it sent the person's browser back with it. Answers the way back they began with.
    public async Task<string?> FinishAsync(string householdId, string userId, string? state, string? code)
    {
        if (!_attempts.TryGetValue(userId, out var attempt)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state ?? ""), Encoding.UTF8.GetBytes(attempt.State)))
        {
            throw new MailboxNotLinkedException("That answer is for another attempt: start again from your account page.");
        }

        // A code is spent by asking with it, so the attempt is over whatever comes of it.
        _attempts.TryRemove(KeyValuePair.Create(userId, attempt));
        if (attempt.Until <= clock.Time.GetUtcNow())
        {
            throw new MailboxNotLinkedException("That attempt has expired: start again.", attempt.ReturnUrl);
        }

        if (string.IsNullOrEmpty(code))
        {
            throw new MailboxNotLinkedException("It was declined at Microsoft.", attempt.ReturnUrl);
        }

        var (tokens, who) = await SignedInAsync(attempt, code);
        return await changes.InTurnAsync(userId, async () =>
        {
            await KeepAsync(householdId, userId, tokens, who);
            return attempt.ReturnUrl;
        }, CancellationToken.None);
    }

    // Forgotten here with its sign-in; the mail server forgets what it kept once it is no longer told of it.
    public Task<bool> UnlinkAsync(string userId, string mailboxId, CancellationToken ct) =>
        changes.InTurnAsync(userId, async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(ct);
            return await db.Mailboxes.Where(m => m.Id == mailboxId && m.UserId == userId).ExecuteDeleteAsync(ct) > 0;
        }, ct);

    // A way into the mailbox, or why there is none. `Refused` is the fingerprint of a token its provider refused,
    // which is refreshed unless it already was.
    public Task<(MailboxAccess? Access, MailboxRefusal? Refusal)> AccessAsync(MailboxAccessQuery query, CancellationToken ct) =>
        changes.InTurnAsync<(MailboxAccess?, MailboxRefusal?)>(query.UserId, async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(ct);
            var mailbox = await db.Mailboxes.SingleOrDefaultAsync(
                m => m.Id == query.MailboxId && m.UserId == query.UserId && m.TenantId == query.HouseholdId, ct);
            if (mailbox is null)
            {
                return (null, MailboxRefusal.NotLinked);
            }

            if (await db.Users.AnyAsync(u => u.Id == mailbox.UserId && u.DisabledAt != null, ct)
                || await db.Tenants.AnyAsync(t => t.Id == mailbox.TenantId && t.SuspendedAt != null, ct))
            {
                return (null, MailboxRefusal.Stopped);
            }

            return mailbox.SignIn is not null && await FreshAsync(db, mailbox, query.Refused, ct) is { } signIn
                ? (new MailboxAccess(mailbox.Provider)
                {
                    Token = new MailboxToken(signIn.AccessToken, (int)(signIn.AccessExpiresAt - clock.Time.GetUtcNow()).TotalSeconds)
                }, null)
                : (null, MailboxRefusal.Ended);
        }, ct);

    private async Task<(OAuthTokens Tokens, OutlookIdentity Who)> SignedInAsync(Attempt attempt, string code)
    {
        try
        {
            var tokens = await outlook.ExchangeAsync(attempt.RedirectUri, code, attempt.Verifier);
            if (tokens.RefreshToken is not { Length: > 0 } || !OutlookClient.MayWorkMail(tokens))
            {
                throw new MailboxNotLinkedException(
                    "You signed in, but did not allow everything it asks for: start again and allow it all.", attempt.ReturnUrl);
            }

            return (tokens, await outlook.IdentityAsync(tokens.IdToken, attempt.Nonce)
                            ?? throw new MailboxNotLinkedException(
                                "Microsoft's answer does not say whose mailbox it is: start again.", attempt.ReturnUrl));
        }
        catch (OAuthRefusedException ex)
        {
            logger.LogWarning("A mailbox was not linked: {Reason}", ex.Message);
            throw new MailboxNotLinkedException($"Microsoft did not finish the sign-in ({ex.Code}): start again.", attempt.ReturnUrl);
        }
        catch (Exception ex) when (OAuthProvider.Unreachable(ex))
        {
            logger.LogWarning("A mailbox was not linked: {Reason}", ex.Message);
            throw new MailboxNotLinkedException("Microsoft could not be reached: start again in a while.", attempt.ReturnUrl);
        }
    }

    // Not the request's to cancel, as nothing after Microsoft's answer is: the code that brought it is spent.
    private async Task KeepAsync(string householdId, string userId, OAuthTokens tokens, OutlookIdentity who)
    {
        await using var db = await contexts.CreateDbContextAsync(CancellationToken.None);
        var now = clock.Time.GetUtcNow();
        var mailbox = await db.Mailboxes.SingleOrDefaultAsync(
            m => m.UserId == userId && m.Provider == MailProviders.Outlook && m.Subject == who.Subject, CancellationToken.None);
        if (mailbox is null)
        {
            mailbox = new Mailbox
            {
                Id = Store.Tokens.NewId(), TenantId = householdId, UserId = userId, Provider = MailProviders.Outlook,
                Subject = who.Subject, Address = who.Address
            };
            db.Mailboxes.Add(mailbox);
        }

        mailbox.Address = who.Address;
        mailbox.LinkedAt = now;
        await WorkedAsync(db, mailbox, new OutlookSignIn(tokens.RefreshToken!, tokens.AccessToken, now.AddSeconds(tokens.ExpiresIn)));
    }

    // The sign-in with a token good for a while yet, or null where the provider ended it.
    private async Task<OutlookSignIn?> FreshAsync(AccountsDbContext db, Mailbox mailbox, string? refused, CancellationToken ct)
    {
        var signIn = OutlookSignIn.Open(mailbox, await dataKeys.OfAsync(db, mailbox.TenantId, clock.Time.GetUtcNow(), ct));
        var left = signIn.AccessExpiresAt - clock.Time.GetUtcNow();
        var isRefused = refused is not null && refused == MailboxToken.FingerprintOf(signIn.AccessToken);
        if (!isRefused && left >= settings.Outlook.RefreshMargin)
        {
            return signIn;
        }

        try
        {
            var tokens = await outlook.RefreshAsync(signIn.RefreshToken);
            var refreshed = new OutlookSignIn(
                tokens.RefreshToken is { Length: > 0 } next ? next : signIn.RefreshToken,
                tokens.AccessToken, clock.Time.GetUtcNow().AddSeconds(tokens.ExpiresIn));
            await WorkedAsync(db, mailbox, refreshed);
            return refreshed;
        }
        catch (OAuthRefusedException ex) when (ex.Ends)
        {
            logger.LogWarning("The sign-in of mailbox {Mailbox} is over ({Code})", mailbox.Id, ex.Code);
            mailbox.SignIn = null;
            await FailedAsync(db, mailbox);
            return null;
        }
        catch (Exception ex) when (OAuthProvider.Unreachable(ex) || ex is OAuthRefusedException)
        {
            logger.LogWarning("The sign-in of mailbox {Mailbox} could not be refreshed: {Reason}", mailbox.Id, ex.Message);
            if (!isRefused && left > TimeSpan.Zero)
            {
                return signIn;
            }

            await FailedAsync(db, mailbox);
            throw new MailboxUnavailableException(ex.Message);
        }
    }

    private async Task WorkedAsync(AccountsDbContext db, Mailbox mailbox, OutlookSignIn signIn)
    {
        var now = clock.Time.GetUtcNow();
        mailbox.SignIn = signIn.SealFor(mailbox, await dataKeys.OfAsync(db, mailbox.TenantId, now, CancellationToken.None));
        mailbox.LastWorkedAt = now;
        mailbox.FailingSince = null;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task FailedAsync(AccountsDbContext db, Mailbox mailbox)
    {
        mailbox.FailingSince ??= clock.Time.GetUtcNow();
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private sealed record Attempt(
        string State, string Nonce, string Verifier, string RedirectUri, string? ReturnUrl, DateTimeOffset Until);
}
using Accounts.Links;
using Accounts.Sessions;
using Accounts.Signing;
using Accounts.Store;
using Domain.DTOs.Channel;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Internal;

// What a channel server asks: whose account is the identity it saw. Asked server to server with the
// credential the caller already holds for its own /mcp (InternalApi), never by a browser.
public sealed record IdentityQuery(string Channel, string Identity);

// The assertion vouches for the rest: signed for the channel asked about, it is what the channel
// server carries on the turn it starts and what the agent believes.
public sealed record ResolvedIdentity(
    string TenantId, string UserId, string DisplayName, string Assertion, bool HouseholdSuspended = false);

public sealed record GuestQuery(string Channel);

public sealed record HouseholdGuest(string TenantId, string Assertion);

public static class IdentityResolution
{
    public const string Path = "/resolve";
    public const string GuestPath = "/guest";

    // The channels whose identity is the account's own id: a voice profile is named after the user id
    // it belongs to. The chat client's person is not resolved here by id, which would let whoever
    // holds the chat hub's credential mint anybody: it is a live session's (SessionRefresh).
    private static readonly string[] _accountIdChannels = [ChannelIds.Voice];

    // The channels whose identity a row of its own links to a person: a numeric Telegram id, written
    // when the bot redeemed the person's invite or link code.
    private static readonly string[] _linkedIdentityChannels = [TelegramLinks.Channel];

    // The channels with a household guest: a satellite hears whoever is in the house, and somebody
    // no voice profile matched is still somebody the house works for, as no person. Every other
    // channel knows who sent what it carries.
    private static readonly string[] _guestChannels = [ChannelIds.Voice];

    public static void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPost(Path, async (
            HttpContext http, IdentityQuery query, IDbContextFactory<AccountsDbContext> contexts, Assertions assertions,
            CancellationToken ct) =>
        {
            if (!_linkedIdentityChannels.Contains(query.Channel) && !_accountIdChannels.Contains(query.Channel))
            {
                return Results.BadRequest();
            }

            if (!InternalCallers.MayAskAbout(http, query.Channel))
            {
                return InternalCallers.NotYours;
            }

            // A household's server finds its own household's people and no one else's: anyone else
            // is nobody to it. A member an owner disabled is nobody to every channel: their Telegram
            // reaches the bot as a stranger's, and their voice is the household's guest.
            var household = InternalCallers.Household(http);
            await using var db = await contexts.CreateDbContextAsync(ct);
            var people = (_linkedIdentityChannels.Contains(query.Channel)
                    ? db.LinkedIdentities
                        .Where(i => i.Channel == query.Channel && i.Identity == query.Identity)
                        .Join(db.Users, i => i.UserId, u => u.Id, (_, u) => u)
                    : db.Users.Where(u => u.Id == query.Identity))
                .Where(u => (household == null || u.TenantId == household) && u.DisabledAt == null);

            // A suspended household's person is told so by the channel rather than vouched for, and is no
            // stranger either: they are who they are, let in nowhere until it is resumed. So is a person
            // whose WebChat is off on a channel that closes with it (Telegram; voice is the household's).
            return await people
                    .Select(u => new { User = u, Suspended = db.Tenants.Any(t => t.Id == u.TenantId && t.SuspendedAt != null) })
                    .FirstOrDefaultAsync(ct) switch
            {
                null => Results.NotFound(),
                { Suspended: true } => Suspended,
                { User: var user } when WebChatAccess.Guards(query.Channel) && !WebChatAccess.IsOn(user) => WebChatOff(http),
                { User: var user } => Results.Ok(
                    new ResolvedIdentity(user.TenantId, user.Id, user.DisplayName, assertions.Of(user, query.Channel)))
            };
        });

        // The guest of the household whose satellite heard them: a household's server asks about its
        // own, and a deployment voice server — the home's, until it moves into the tenant kit — the
        // home household's.
        routes.MapPost(GuestPath, async (
            HttpContext http, GuestQuery query, IDbContextFactory<AccountsDbContext> contexts, Assertions assertions,
            CancellationToken ct) =>
        {
            if (!_guestChannels.Contains(query.Channel))
            {
                return Results.BadRequest();
            }

            if (!InternalCallers.MayAskAbout(http, query.Channel))
            {
                return InternalCallers.NotYours;
            }

            var household = InternalCallers.Household(http);
            await using var db = await contexts.CreateDbContextAsync(ct);
            var tenant = await db.Tenants.SingleAsync(t => household == null ? t.IsHome : t.Id == household, ct);
            return tenant.SuspendedAt is null
                ? Results.Ok(new HouseholdGuest(tenant.Id, assertions.OfGuest(tenant.Id, query.Channel)))
                : Suspended;
        });
    }

    public static IResult Suspended => Results.StatusCode((int)SuspendedHouseholdAnswer.Status);

    public static IResult WebChatOff(HttpContext http)
    {
        http.Response.Headers[WebChatOffAnswer.Header] = WebChatOffAnswer.Refusal;
        return Results.StatusCode((int)WebChatOffAnswer.Status);
    }
}
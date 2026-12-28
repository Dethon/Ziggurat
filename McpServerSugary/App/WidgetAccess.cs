using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Domain.Contracts;
using Domain.DTOs.Channel;
using McpServerSugary.Refusals;
using McpServerSugary.Store;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace McpServerSugary.App;

// Who a widget's address reads for. The proxy's session check is not in front of /widget, so this stands
// in for it on every request: the token finds its row, the accounts service vouches afresh for the
// session that made it, and SugaryAccess decides as it does for the app. The log read is the one the row
// names, never one the address names, so nothing added to the address widens it.
//
// A session that ended ends the token for good. An outage shows nothing (the 503 of SugaryApp) and keeps it,
// and a suspended household reads nothing until it is resumed: neither is the person signing out.
internal static class WidgetAccess
{
    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string? TokenIn(PathString afterWidget) =>
        afterWidget.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var token, ..] ? token : null;

    public static async Task<IResult?> AdmitAsync(HttpContext http, string? token, CancellationToken ct)
    {
        if (token is null)
        {
            return Results.NotFound();
        }

        var services = http.RequestServices;
        var hash = Hash(token);
        await using var db = await services.GetRequiredService<IDbContextFactory<SugaryDbContext>>().CreateDbContextAsync(ct);
        var row = await db.WidgetTokens.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(t => t.Hash == hash, ct);
        if (row is null)
        {
            return Results.NotFound();
        }

        var maker = new Account(row.TenantId, row.UserId);
        switch (await services.GetRequiredService<ISessionAccounts>().SessionAsync(row.UserId, row.SessionId, ct))
        {
            case SessionStanding.Live { Person: var live } when live.Account == maker:
                var person = new Person(live.Account, live.Assertion) { SessionId = row.SessionId };
                return await SugaryAccess.AdmitAsync(http, person, row.LogUserId, ct);
            case SessionStanding.Suspended { Person: var suspended } when suspended.Account == maker:
                return new Refusal(RefusalCode.HouseholdSuspended, "This household is suspended.")
                    .Answer(StatusCodes.Status403Forbidden);
            default:
                await db.WidgetTokens.IgnoreQueryFilters().Where(t => t.Hash == hash).ExecuteDeleteAsync(ct);
                return Results.NotFound();
        }
    }
}
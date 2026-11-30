using System.Net.Sockets;
using System.Text.Json;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Mcp.Hosting;
using McpServerApps.Store;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Serving;

// Whether something may be done now for a person with a published app, with no page of theirs open: the
// one judgment for whatever acts on what was only kept (a device they turned notifications on for). Their
// session must still stand, they must be able to open the app on the assertion that gives, and the
// household's `apps` feature must be on. It is held to more than a page is: an approval not read is not
// now, the author's own app included.
//
// What has ended is told apart from what cannot be said now, since only the first may undo what was kept:
// a feature off for a while, an outage, a read that was refused or an app that serves nothing just now
// (a server rolled back may not read its manifest) has ended nothing.
public sealed class AppStandings(
    SessionRenewals sessions, AppAccess access, IHouseholdConfiguration households, ILogger<AppStandings> logger)
{
    internal async Task<AppStanding> OfAsync(BuiltApp app, Account person, string sessionId, CancellationToken ct)
    {
        switch (await sessions.RenewAsync(person, sessionId, ct))
        {
            case SessionRenewal.Live { Assertion: var assertion }:
                return await OnAsync(app, person, new ViewerProof.Assertion(assertion, sessionId), ct);
            case SessionRenewal.Ended or SessionRenewal.SomebodyElses:
                return new AppStanding.SessionOver();
            default:
                return new AppStanding.NotNow();
        }
    }

    private async Task<AppStanding> OnAsync(BuiltApp app, Account person, ViewerProof.Assertion proof, CancellationToken ct) =>
        await access.OfAsync(person, proof, new AppOrigin(app.Id, Preview: false), ct) switch
        {
            AppOpening.Closed { Ended: true } => new AppStanding.AccessOver(),
            AppOpening.Open { Approval: ApprovalReading.Settled } open when await FeatureOnAsync(app, proof, ct) =>
                new AppStanding.Stands(proof, open),
            _ => new AppStanding.NotNow()
        };

    private async Task<bool> FeatureOnAsync(BuiltApp app, ViewerProof.Assertion proof, CancellationToken ct)
    {
        try
        {
            return (await CallHousehold.OfPerson(app.HouseholdId, proof.Token, households).AppsFeatureAsync(ct)).On;
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or JsonException or HouseholdConfigRefusedException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Could not read whether household {Household}'s apps feature is on; app {App} does nothing for now",
                app.HouseholdId, app.Id);
            return false;
        }
    }
}

internal abstract record AppStanding
{
    // With the proof to act on, and the app as this person is granted it.
    public sealed record Stands(ViewerProof.Assertion Proof, AppOpening.Open Opening) : AppStanding;

    // This session no longer stands for them; another of theirs may.
    public sealed record SessionOver : AppStanding;

    // They may no longer open the app.
    public sealed record AccessOver : AppStanding;

    // Nothing has ended, and nothing may be done now.
    public sealed record NotNow : AppStanding;
}
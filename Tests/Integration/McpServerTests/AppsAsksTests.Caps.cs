using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs.Household;
using Domain.Tools;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public sealed partial class AppsAsksTests
{
    // Asking again sooner changes nothing, so it is no retry.
    [Fact]
    public async Task AnAskPastTheDailyCap_IsRefusedNamingTheLimit_BeforeAnyTurn()
    {
        var clock = new FakeTimeProvider(_capStart);
        await using var apps = await CappedAsync(2, clock);
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);
        await AnsweredAsync(apps, agent, host, session);
        clock.Advance(TimeSpan.FromHours(1));
        await AnsweredAsync(apps, agent, host, session);

        using var response = await apps.AskAsync(host, """{"text":"Hi"}""", session);

        await ShouldBeCappedAsync(response, 2, freesAt: _capStart + TimeSpan.FromDays(1));
        await NothingAskedAsync(agent);
    }

    [Fact]
    public async Task AnAskRefusedBeforeItWasSent_CountsNothing()
    {
        await using var apps = await CappedAsync(1, new FakeTimeProvider(_capStart));
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);

        using var unheard = await apps.AskAsync(host, """{"text":"Hi"}""", session);
        var agent = await apps.AgentAsync();
        using var malformed = await apps.AskAsync(host, """{"text":""}""", session);
        using var expired = await apps.AskAsync(host, FollowUp("never-opened", "And now?"), session);
        await AnsweredAsync(apps, agent, host, session);
        using var capped = await apps.AskAsync(host, """{"text":"Hi"}""", session);

        unheard.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        malformed.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        expired.StatusCode.ShouldBe(HttpStatusCode.Gone);
        await ShouldBeCappedAsync(capped, 1, freesAt: _capStart + TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task EveryViewerOfAnApp_SharesOneCount_WhileAnotherAppOrHouseholdHasItsOwn()
    {
        await using var apps = await CappedAsync(1, new FakeTimeProvider(_capStart));
        var agent = await apps.AgentAsync();
        var id = await InstructedAppAsync(apps);
        var host = apps.Published("glucose", id);
        var preview = apps.Preview("glucose", id);
        apps.Spaces.Share(AppsServer.Her.TenantId, id, approved: new AppReach());
        var other = apps.Published("carbs", await InstructedAppAsync(apps, "carbs"));
        var neighbours = apps.Published("glucose", await InstructedAppAsync(apps, author: AppsServer.Neighbour));
        await AnsweredAsync(apps, agent, host, apps.SessionFor(AppsServer.Her, host));

        using var his = await apps.AskAsync(host, """{"text":"Hi"}""", apps.SessionFor(AppsServer.Him, host));
        using var previewed = await apps.AskAsync(preview, """{"text":"Hi"}""", apps.SessionFor(AppsServer.Her, preview));
        await ShouldBeCappedAsync(his, 1, freesAt: _capStart + TimeSpan.FromDays(1));
        await ShouldBeCappedAsync(previewed, 1, freesAt: _capStart + TimeSpan.FromDays(1));
        await AnsweredAsync(apps, agent, other, apps.SessionFor(AppsServer.Her, other));
        await AnsweredAsync(apps, agent, neighbours, apps.SessionFor(AppsServer.Neighbour, neighbours));
    }

    // The window rolls: an ask stops counting a day after the minute it was sent in.
    [Fact]
    public async Task AnAskADayOld_StopsCounting()
    {
        var clock = new FakeTimeProvider(_capStart);
        await using var apps = await CappedAsync(1, clock);
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);
        clock.Advance(TimeSpan.FromSeconds(30));
        await AnsweredAsync(apps, agent, host, session);

        clock.Advance(TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1));
        using var capped = await apps.AskAsync(host, """{"text":"Hi"}""", session);
        await ShouldBeCappedAsync(capped, 1, freesAt: _capStart + TimeSpan.FromDays(1));
        clock.Advance(TimeSpan.FromSeconds(30));

        await AnsweredAsync(apps, agent, host, session);
    }

    // The counts are kept on the server's volume, so a restart lifts no cap.
    [Fact]
    public async Task TheCounts_OutliveARestart()
    {
        var clock = new FakeTimeProvider(_capStart);
        await using var apps = await CappedAsync(1, clock);
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        await AnsweredAsync(apps, agent, host, apps.SessionFor(AppsServer.Her, host));

        await using var restarted = await CappedAsync(1, clock, from: apps.Settings.StoragePath);
        using var response = await restarted.AskAsync(host, """{"text":"Hi"}""", restarted.SessionFor(AppsServer.Her, host));

        await ShouldBeCappedAsync(response, 1, freesAt: _capStart + TimeSpan.FromDays(1));
    }

    // An owner's caps stand before the deployment's: an app's own cap first, else its household's default,
    // else Asks:DailyCap — here 0 for one app, 1 for the household's other app, the deployment's 2 for the
    // neighbour's app, whose household set none.
    [Fact]
    public async Task TheLimit_IsTheAppsOwnCap_ElseItsHouseholds_ElseTheDeployments()
    {
        await using var apps = await CappedAsync(2, new FakeTimeProvider(_capStart));
        var agent = await apps.AgentAsync();
        var ownId = await InstructedAppAsync(apps);
        var own = apps.Published("glucose", ownId);
        var households = apps.Published("carbs", await InstructedAppAsync(apps, "carbs"));
        var neighbours = apps.Published("glucose", await InstructedAppAsync(apps, author: AppsServer.Neighbour));
        apps.AskCaps.Set(AppsServer.Her.TenantId, new AppAsksSection { DailyCap = 1, Apps = new Dictionary<string, int> { [ownId] = 0 } });

        using var none = await apps.AskAsync(own, """{"text":"Hi"}""", apps.SessionFor(AppsServer.Her, own));
        await AnsweredAsync(apps, agent, households, apps.SessionFor(AppsServer.Her, households));
        using var one = await apps.AskAsync(households, """{"text":"Hi"}""", apps.SessionFor(AppsServer.Her, households));
        await AnsweredAsync(apps, agent, neighbours, apps.SessionFor(AppsServer.Neighbour, neighbours));
        await AnsweredAsync(apps, agent, neighbours, apps.SessionFor(AppsServer.Neighbour, neighbours));
        using var two = await apps.AskAsync(neighbours, """{"text":"Hi"}""", apps.SessionFor(AppsServer.Neighbour, neighbours));

        await ShouldBeCappedAsync(none, 0, freesAt: null);
        await ShouldBeCappedAsync(one, 1, freesAt: _capStart + TimeSpan.FromDays(1));
        await ShouldBeCappedAsync(two, 2, freesAt: _capStart + TimeSpan.FromDays(1));
        await NothingAskedAsync(agent);
    }

    // Never the deployment's instead, which could lift a cap an owner set lower. An outage or an answer that
    // does not parse is a transient dependency (never a 500); a refusal of the viewer's proof a denial.
    [Theory]
    [InlineData("down", HttpStatusCode.ServiceUnavailable, ToolError.Codes.TransientDependency)]
    [InlineData("slow", HttpStatusCode.ServiceUnavailable, ToolError.Codes.TransientDependency)]
    [InlineData("malformed", HttpStatusCode.ServiceUnavailable, ToolError.Codes.TransientDependency)]
    [InlineData("refused", HttpStatusCode.UnprocessableEntity, ToolError.Codes.PermissionDenied)]
    public async Task CapsThatCannotBeRead_RefuseTheAsk_SendingAndCountingNothing(string how, HttpStatusCode status, string code)
    {
        await using var apps = await CappedAsync(1, new FakeTimeProvider(_capStart));
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);
        apps.AskCaps.Down = how == "down";
        apps.AskCaps.Refuses = how == "refused";
        apps.AskCaps.TimesOut = how == "slow";
        apps.AskCaps.Malformed = how == "malformed";

        using var response = await apps.AskAsync(host, """{"text":"Hi"}""", session);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(status, body);
        JsonNode.Parse(body)!["errorCode"]!.GetValue<string>().ShouldBe(code);
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        await NothingAskedAsync(agent);
        apps.AskCaps.Down = apps.AskCaps.Refuses = apps.AskCaps.TimesOut = apps.AskCaps.Malformed = false;
        await AnsweredAsync(apps, agent, host, session);
    }
}
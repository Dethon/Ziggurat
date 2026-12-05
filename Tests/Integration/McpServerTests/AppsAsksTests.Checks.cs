using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using McpServerApps.Asks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public sealed partial class AppsAsksTests
{
    // The session holds no `apps` assertion, only the `./check` call's own token, which goes in the
    // assertion's place and never beside one.
    [Fact]
    public async Task AnAskFromACheck_IsSentOnItsCallToken_InPlaceOfAnAssertion_WithThePreviewsInstructions()
    {
        var preview = _apps.Preview("glucose", _id);
        var session = _apps.CheckSessionFor(AppsServer.Her, preview, "a-call-token", _apps.Clock.GetUtcNow().AddMinutes(1));

        var answer = _apps.AskAsync(preview, """{"text":"Hi"}""", session);
        var turn = await NextTurnAsync(_agent);
        await ReplyAsync(turn, "Hello there.");

        turn.CheckCallToken.ShouldBe("a-call-token");
        turn.Assertion.ShouldBeNull();
        turn.AgentId.ShouldBe("jonas");
        turn.Principal.ShouldBe(new Principal(AppChannels.Apps, AppsServer.Her.UserId, AppsServer.Her));
        turn.AppTurn!.Instructions.ShouldBe(Tree);
        using var response = await answer;
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    // So the check's report lists them under the ask, answered or failed after it wrote.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APreviewAsk_AnswersTheWritesItsTurnMocked_BesideItsAnswerOrItsFailure(bool failed)
    {
        var preview = _apps.Preview("glucose", _id);
        var session = _apps.CheckSessionFor(AppsServer.Her, preview, "a-call-token", _apps.Clock.GetUtcNow().AddMinutes(1));

        var answer = _apps.AskAsync(preview, """{"text":"Start the pasta timer and light the kitchen"}""", session);
        var turn = await NextTurnAsync(_agent);
        await SendAsync(turn, ReplyContentType.Data, """[{"operation":"create","path":"/timers/pasta/timer.json","mocked":true}]""");
        await SendAsync(turn, ReplyContentType.Data,
            """[{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50"],"mocked":true}]""");
        if (failed)
        {
            await SendAsync(turn, ReplyContentType.Error, "Provider returned 502");
        }
        else
        {
            await SendAsync(turn, ReplyContentType.Text, "Done.");
        }

        await SendAsync(turn, ReplyContentType.StreamComplete, "", isComplete: true);

        using var response = await answer;
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        response.StatusCode.ShouldBe(failed ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK, body.ToJsonString());
        body[AppAsks.MockedWritesField]!.ToJsonString().ShouldBe(
            """[{"operation":"create","path":"/timers/pasta/timer.json","mocked":true},"""
            + """{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50"],"mocked":true}]""");
    }

    [Fact]
    public async Task APublishedAsk_NeverAnswersMockedWrites()
    {
        var host = _apps.Published("glucose", _id);

        var answer = _apps.AskAsync(host, """{"text":"Start the pasta timer"}""", _apps.SessionFor(AppsServer.Her, host));
        var turn = await NextTurnAsync(_agent);
        await SendAsync(turn, ReplyContentType.Data, """[{"operation":"create","path":"/timers/pasta/timer.json","mocked":true}]""");
        await ReplyAsync(turn, "Done.");

        using var response = await answer;
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        JsonNode.Parse(body)!.AsObject().ContainsKey(AppAsks.MockedWritesField).ShouldBeFalse(body);
    }

    // Read on the check's own proof: past it, the check is refused as a viewer would be, and its author on the
    // published app too.
    [Fact]
    public async Task AChecksAsks_CountTowardTheAppsCap()
    {
        await using var apps = await CappedAsync(1, new FakeTimeProvider(_capStart));
        var agent = await apps.AgentAsync();
        var id = await InstructedAppAsync(apps);
        var preview = apps.Preview("glucose", id);
        var host = apps.Published("glucose", id);
        var check = apps.CheckSessionFor(AppsServer.Her, preview, "a-call-token", apps.Clock.GetUtcNow().AddMinutes(1));

        await AnsweredAsync(apps, agent, preview, check);
        using var checkedAgain = await apps.AskAsync(preview, """{"text":"Hi"}""", check);
        using var viewed = await apps.AskAsync(host, """{"text":"Hi"}""", apps.SessionFor(AppsServer.Her, host));

        await ShouldBeCappedAsync(checkedAgain, 1, freesAt: _capStart + TimeSpan.FromDays(1));
        await ShouldBeCappedAsync(viewed, 1, freesAt: _capStart + TimeSpan.FromDays(1));
        await NothingAskedAsync(agent);
    }

    // A check is stopped at its deadline, and its call token is good no longer.
    [Fact]
    public async Task AnAskFromACheck_WaitsNoLongerThanTheCheckHasLeft()
    {
        // Ahead of the server's real clock, so the check's session stays open on it however long the setup takes,
        // while what it has left is exactly the span on the asks' own clock.
        var clock = new ArmedClock(DateTimeOffset.UtcNow.AddHours(1));
        await using var apps = await AppsServer.StartAsync(services: s =>
            s.AddSingleton(sp => ActivatorUtilities.CreateInstance<AgentAsks>(sp, (TimeProvider)clock)));
        var agent = await apps.AgentAsync();
        var id = await InstructedAppAsync(apps);
        var preview = apps.Preview("glucose", id);
        var left = TimeSpan.FromSeconds(30);
        var check = apps.CheckSessionFor(AppsServer.Her, preview, "a-call-token", clock.GetUtcNow() + left);

        var answer = apps.AskAsync(preview, """{"text":"Hi"}""", check);
        var turn = await NextTurnAsync(agent);
        await clock.AdvancePastAsync(left);

        using var response = await answer;
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout, body);
        JsonNode.Parse(body)!["message"]!.GetValue<string>().ShouldContain("within 30 seconds");
        (await NextTurnAsync(agent)).ConversationId.ShouldBe(turn.ConversationId);
    }
}
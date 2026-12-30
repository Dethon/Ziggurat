using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools;
using Infrastructure.Clients.Channels;
using McpServerApps.Asks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

public sealed partial class AppsAsksTests
{
    private const string AskWithTools =
        """
        {"text":"What can I cook?","tools":[
          {"name":"find_recipe","description":"Finds my recipes.","parameters":{"type":"object","properties":{"with":{"type":"string"}}}},
          {"name":"clear","description":"Clears the board."}]}
        """;

    // One ask, however often its model calls: its page is answered with each call in turn, the agent with what the
    // page made of it, and the page's last answer is what any ask's is.
    [Fact]
    public async Task AnAsksTools_ReachTheAgent_AndEachCallIsAnsweredByThePage_AllOneAsk()
    {
        await using var apps = await CappedAsync(1, new FakeTimeProvider(_capStart));
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);

        var asking = apps.AskAsync(host, AskWithTools, session);
        var turn = await NextTurnAsync(agent);
        turn.AppTurn!.Tools.Select(tool => tool.Name).ShouldBe(["find_recipe", "clear"]);
        turn.AppTurn.Tools[0].Description.ShouldBe("Finds my recipes.");
        turn.AppTurn.Tools[0].Parameters.GetRawText().ShouldBe("""{"type":"object","properties":{"with":{"type":"string"}}}""");

        var first = CallAsync(agent, turn, "find_recipe", """{"with":"eggs"}""");
        var called = await CalledAsync(asking);
        called["conversation"]!.GetValue<string>().ShouldBe(turn.ConversationId);
        called["call"]!["name"]!.GetValue<string>().ShouldBe("find_recipe");
        called["call"]!["arguments"]!.ToJsonString().ShouldBe("""{"with":"eggs"}""");

        var answering = apps.AnswerCallAsync(host, Answer(called, """["omelette"]"""), session);
        (await first).ShouldBe("""["omelette"]""");
        var second = CallAsync(agent, turn, "clear", "{}");
        var calledAgain = await CalledAsync(answering);
        calledAgain["call"]!["name"]!.GetValue<string>().ShouldBe("clear");

        answering = apps.AnswerCallAsync(host, Failure(calledAgain, "The board is stuck."), session);
        ToolErrorResult.FromEnvelope(JsonNode.Parse(await second))!.Message.ShouldBe("The board is stuck.");
        await ReplyAsync(agent, turn, "An omelette.");

        using var answered = await answering;
        var body = JsonNode.Parse(await answered.Content.ReadAsStringAsync())!;
        answered.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        body.ToJsonString().ShouldBe(
            new JsonObject { ["conversation"] = turn.ConversationId, ["text"] = "An omelette." }.ToJsonString());
        using var capped = await apps.AskAsync(host, """{"text":"Hi"}""", session);
        capped.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    // Its last leg is read as the ask was asked: a schema's reply as its JSON.
    [Fact]
    public async Task AnAskWithToolsAndASchema_IsAnsweredWithTheRepliesJson()
    {
        var host = _apps.Published("glucose", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);
        var ask = JsonNode.Parse(AskForCarbs)!;
        ask["tools"] = JsonNode.Parse(AskWithTools)!["tools"]!.DeepClone();

        var asking = _apps.AskAsync(host, ask.ToJsonString(), session);
        var turn = await NextTurnAsync(_agent);
        turn.ResponseFormat!.Name.ShouldBe("carbs");
        var call = CallAsync(_agent, turn, "clear", "{}");
        var answering = _apps.AnswerCallAsync(host, Answer(await CalledAsync(asking), "null"), session);
        await call;
        await ReplyAsync(turn, """{"grams":12}""");

        using var answered = await answering;
        JsonNode.Parse(await answered.Content.ReadAsStringAsync())!["value"]!.ToJsonString().ShouldBe("""{"grams":12}""");
    }

    // A turn that failed while the page had its call is told at the page's answer, as any failed turn is.
    [Fact]
    public async Task ATurnThatFailsWhileThePageHasItsCall_IsTheFailure_AtItsAnswer()
    {
        var host = _apps.Preview("glucose", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);

        var (turn, called, _) = await CalledFromAsync(_apps, _agent, host, session);
        await SendAsync(turn, ReplyContentType.Error, "Provider returned 502");
        await SendAsync(turn, ReplyContentType.StreamComplete, "", isComplete: true);

        using var answered = await _apps.AnswerCallAsync(host, Answer(called, "1"), session);
        answered.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await answered.Content.ReadAsStringAsync())![AppAsks.FailureField]!.GetValue<string>()
            .ShouldBe("Provider returned 502");
    }

    // One answer for them all, so it tells nobody that another's ask is running; the ask it was not waits on.
    [Fact]
    public async Task AnAnswerThatIsNotItsPagesOwn_OrNamesAnotherCall_IsOver_AndTheTurnGoesOnWaiting()
    {
        var host = _apps.Published("glucose", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);
        var preview = _apps.Preview("glucose", _id);
        // Another member may open it too: it is the ask that is not his.
        _apps.Spaces.Share(AppsServer.Her.TenantId, _id, approved: new AppReach());
        var (turn, called, call) = await CalledFromAsync(_apps, _agent, host, session);
        var otherCall = called.DeepClone();
        otherCall["call"]!["id"] = "another";
        var otherTurn = called.DeepClone();
        otherTurn["turn"] = "another";

        await ShouldBeOverAsync(_apps.AnswerCallAsync(host, Answer(called, "1"), _apps.SessionFor(AppsServer.Him, host)));
        await ShouldBeOverAsync(_apps.AnswerCallAsync(preview, Answer(called, "1"), _apps.SessionFor(AppsServer.Her, preview)));
        await ShouldBeOverAsync(_apps.AnswerCallAsync(host, Answer(otherCall, "1"), session));
        await ShouldBeOverAsync(_apps.AnswerCallAsync(host, Answer(otherTurn, "1"), session));
        (await _apps.StopAskAsync(host, Stop(called), _apps.SessionFor(AppsServer.Him, host))).StatusCode
            .ShouldBe(HttpStatusCode.NoContent);
        call.IsCompleted.ShouldBeFalse();

        var answering = _apps.AnswerCallAsync(host, Answer(called, "\"Eggs\""), session);
        (await call).ShouldBe("Eggs");
        await ShouldBeOverAsync(_apps.AnswerCallAsync(host, Answer(called, "\"Twice\""), session));
        await ReplyAsync(turn, "Eggs.");
        (await answering).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldBeOverAsync(_apps.AnswerCallAsync(host, Answer(called, "\"Late\""), session));
    }

    // Between its requests nothing but this says the page gave up, and the turn is stopped as one given up on in a
    // request is.
    [Fact]
    public async Task APageThatStopsWhileItHasACall_CancelsTheTurn_AndTheCallIsToldThePageIsGone()
    {
        var host = _apps.Published("glucose", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);
        var (turn, called, call) = await CalledFromAsync(_apps, _agent, host, session);

        using var stopped = await _apps.StopAskAsync(host, Stop(called), session);

        stopped.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await call).ShouldBe(AppAsks.PageGone);
        await ShouldBeCancelledAsync(_agent, turn);
        await ShouldBeOverAsync(_apps.AnswerCallAsync(host, Answer(called, "1"), session));
    }

    [Fact]
    public async Task APageThatGivesUpWaitingAfterItsAnswer_CancelsTheTurn()
    {
        var host = _apps.Published("glucose", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);
        var (turn, called, call) = await CalledFromAsync(_apps, _agent, host, session);
        using var giveUp = new CancellationTokenSource();

        var answering = _apps.AnswerCallAsync(host, Answer(called, "1"), session, ct: giveUp.Token);
        await call;
        await giveUp.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(answering);
        await ShouldBeCancelledAsync(_agent, turn);
    }

    // The page's own time to carry a call out, apart from the assistant's: a page closed meanwhile answers nothing.
    [Fact]
    public async Task ACallThePageNeverAnswers_EndsTheAsk_AfterItsOwnWait()
    {
        await using var timed = await TimedAsync();
        var (turn, called, call) = await CalledFromAsync(timed.Apps, timed.Agent, timed.Host, timed.Session);

        await timed.Clock.AdvancePastAsync(timed.Apps.Settings.Asks.ToolTimeout);

        (await call).ShouldBe(AppAsks.PageGone);
        await ShouldBeCancelledAsync(timed.Agent, turn);
        await ShouldBeOverAsync(timed.Apps.AnswerCallAsync(timed.Host, Answer(called, "1"), timed.Session));
    }

    // Each answer starts the assistant's wait again, or an ask of many calls would run out however quick each was.
    [Fact]
    public async Task TheAssistantsWait_StartsAgainAtEachAnswer()
    {
        await using var timed = await TimedAsync();
        var wait = timed.Apps.Settings.Asks.Timeout;
        var asking = timed.Apps.AskAsync(timed.Host, AskWithTools, timed.Session);
        var turn = await NextTurnAsync(timed.Agent);
        await timed.Clock.AdvancePastLiveAsync(wait, wait - TimeSpan.FromSeconds(1));
        var call = CallAsync(timed.Agent, turn, "clear", "{}");
        var called = await CalledAsync(asking);

        var answering = timed.Apps.AnswerCallAsync(timed.Host, Answer(called, "1"), timed.Session);
        await call;
        await timed.Clock.AdvancePastLiveAsync(wait, wait - TimeSpan.FromSeconds(1));
        answering.IsCompleted.ShouldBeFalse();
        timed.Clock.Advance(TimeSpan.FromSeconds(1));

        using var response = await answering;
        response.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout);
        await ShouldBeCancelledAsync(timed.Agent, turn);
    }

    // What bounds a model that never stops calling: one more is refused in words, and its page hears of none.
    [Fact]
    public async Task ACallPastTheMostAnAskMayMake_IsRefusedToTheModel_AndNeverReachesThePage()
    {
        await using var apps = await AppsServer.StartAsync(configure: s => s with { Asks = s.Asks with { MaxToolCalls = 1 } });
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        var session = apps.SessionFor(AppsServer.Her, host);
        var (turn, called, call) = await CalledFromAsync(apps, agent, host, session);

        var answering = apps.AnswerCallAsync(host, Answer(called, "1"), session);
        await call;
        (await CallAsync(agent, turn, "clear", "{}")).ShouldBe(AppAsks.TooManyToolCalls);
        await ReplyAsync(agent, turn, "Done.");

        using var answered = await answering;
        JsonNode.Parse(await answered.Content.ReadAsStringAsync())!["text"]!.GetValue<string>().ShouldBe("Done.");
    }

    // After a restart of this server, a turn it no longer knows has no page.
    [Fact]
    public async Task ACallOfATurnNobodyWaitsOn_IsToldThePageIsGone() =>
        (await _agent.CallPageToolAsync(
            new CallPageToolParams { TurnKey = "unknown", Tool = "clear", Arguments = JsonDocument.Parse("{}").RootElement },
            CancellationToken.None)).ShouldBe(AppAsks.PageGone);

    private sealed record Timed(AppsServer Apps, ArmedClock Clock, McpChannelConnection Agent, string Host, string Session) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Apps.DisposeAsync();
    }

    private static async Task<Timed> TimedAsync()
    {
        var clock = new ArmedClock();
        var apps = await AppsServer.StartAsync(services: s =>
            s.AddSingleton(sp => ActivatorUtilities.CreateInstance<AgentAsks>(sp, (TimeProvider)clock)));
        var agent = await apps.AgentAsync();
        var host = apps.Published("glucose", await InstructedAppAsync(apps));
        return new Timed(apps, clock, agent, host, apps.SessionFor(AppsServer.Her, host));
    }

    private static async Task<(ChannelMessage Turn, JsonNode Called, Task<string> Call)> CalledFromAsync(
        AppsServer apps, McpChannelConnection agent, string host, string session)
    {
        var asking = apps.AskAsync(host, AskWithTools, session);
        var turn = await NextTurnAsync(agent);
        var call = CallAsync(agent, turn, "find_recipe", "{}");
        return (turn, await CalledAsync(asking), call);
    }

    private static Task<string> CallAsync(McpChannelConnection agent, ChannelMessage turn, string tool, string arguments) =>
        agent.CallPageToolAsync(new CallPageToolParams
        {
            TurnKey = turn.TurnKey!, Tool = tool, Arguments = JsonDocument.Parse(arguments).RootElement
        }, CancellationToken.None);

    private static async Task<JsonNode> CalledAsync(Task<HttpResponseMessage> leg)
    {
        using var response = await leg;
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!["call"] is null ? throw new ShouldAssertException($"no call: {body}") : JsonNode.Parse(body)!;
    }

    private static JsonObject Naming(JsonNode called) => new()
    {
        ["turn"] = called["turn"]!.GetValue<string>(), ["call"] = called["call"]!["id"]!.GetValue<string>()
    };

    private static string Answer(JsonNode called, string result)
    {
        var answer = Naming(called);
        answer["result"] = JsonNode.Parse(result);
        return answer.ToJsonString();
    }

    private static string Failure(JsonNode called, string error)
    {
        var answer = Naming(called);
        answer["error"] = error;
        return answer.ToJsonString();
    }

    private static string Stop(JsonNode called) => new JsonObject { ["turn"] = called["turn"]!.GetValue<string>() }.ToJsonString();

    private static async Task ShouldBeOverAsync(Task<HttpResponseMessage> answered)
    {
        using var response = await answered;
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.GatewayTimeout, body);
        body.ShouldBe(AppAsks.Over.ToNode().ToJsonString());
    }

    private static async Task ShouldBeCancelledAsync(McpChannelConnection agent, ChannelMessage turn)
    {
        var cancel = await NextTurnAsync(agent);
        cancel.Sender.ShouldBe(ChannelProtocol.SystemSender);
        cancel.ConversationId.ShouldBe(turn.ConversationId);
        cancel.AgentId.ShouldBe("jonas");
    }
}
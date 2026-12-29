using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Household;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.WebChat.Client.Fixtures;
using static Tests.Integration.Fixtures.FakeOpenAiSocket;

namespace Tests.Integration.Agents;

// A conversation on a ChatGPT plan is asked over one WebSocket, each request saying only what is new: what
// the host is shown is always what the whole request would have shown it.
public sealed class ChatGptPlanSocketTests : IAsyncLifetime
{
    private const string Household = "0123456789abcdef0123456789abcdef";
    private const string Luna = "openai/gpt-6-luna";
    private const string Astra = "openai/gpt-6.3-astra";
    private static readonly byte[] _picture = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31 >> 3))];

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingLogger<ChatGptPlanSessions> _log = new();
    private readonly Tokens _tokens = new();
    private readonly SocketsHttpHandler _transport = new();
    private FakeOpenAiSocket _openAi = null!;
    private ChatGptPlanSessions _sessions = null!;

    public async Task InitializeAsync()
    {
        _openAi = await StartAsync();
        _sessions = new ChatGptPlanSessions(
            _tokens, new ChatGptPlanOptions { ApiUrl = $"{_openAi.Root}v1/", WebSocket = true, SocketIdle = TimeSpan.FromMinutes(30) }, _clock, _log);
    }

    public async Task DisposeAsync()
    {
        await _openAi.DisposeAsync();
        _transport.Dispose();
    }

    [Fact]
    public async Task EachRequest_SaysOnlyWhatIsNew_AndTheHostHoldsTheWholeConversation()
    {
        using var client = Client();
        var talk = Talk("look at this", _picture);
        _openAi.Answers = asked => asked.Held.Count < 4
            ? new([Reasoning("SEAL"), Message("Looking."), Call("call_1", """{"path": "a\u003cb", "n": 1.0}""")])
            : FakeOpenAiSocket.Said("Done.");

        await SayAsync(client, talk);
        talk.Add(Result("call_1", "looked", _picture));
        (await SayAsync(client, talk)).ShouldBe("Done.");
        talk.Add(new ChatMessage(ChatRole.User, "thanks"));
        await SayAsync(client, talk);

        var asked = _openAi.Requests;
        asked.Select(a => (a.By, a.Line)).ShouldBe([("socket", 1), ("socket", 1), ("socket", 1)]);
        asked.Select(a => a.After).ShouldBe([null, "resp_1", "resp_2"]);
        asked[1].Kinds.ShouldBe(["function_call_output"]);
        asked[2].Kinds.ShouldBe(["message"]);
        // The picture went twice, once in each message that holds it, and not a third time.
        asked.Select(a => a.Bytes > _picture.Length).ShouldBe([true, true, false]);

        // As a client with no line open sends the same conversation: whole.
        using var other = Client();
        await SayAsync(other, talk[..^1]);
        Shown(asked[2]).ShouldBe(Shown(_openAi.Requests[^1]));
        _openAi.Requests[^1].After.ShouldBeNull();
    }

    // The turn that called its tools sent their answers as they came; the next one reads the whole conversation
    // off its history, and still says only what is new.
    [Fact]
    public async Task ATurnAfterOneThatCalledTools_SaysOnlyWhatIsNew_WhateverShapeTheirAnswersCameIn()
    {
        using var client = Client();
        var talk = Talk("find it");
        _openAi.Answers = asked => asked.Held.Count < 4
            ? new([Call("call_1", "{}"), Call("call_2", "{}"), Call("call_3", "{}")])
            : FakeOpenAiSocket.Said("Found.");
        await SayAsync(client, talk);
        talk.Add(new ChatMessage(ChatRole.Tool,
        [
            new FunctionResultContent("call_1", "A page \"quoted\"\n\n{\"status\":\"success\"}"),
            new FunctionResultContent("call_2", new TextContent("""{"ok":true}""")),
            new FunctionResultContent("call_3", JsonSerializer.SerializeToElement("the skill's \"body\""))
        ]));
        await SayAsync(client, talk);

        talk = ReadBack.Of(talk);
        talk.Add(new ChatMessage(ChatRole.User, "thanks"));
        await SayAsync(client, talk);

        var asked = _openAi.Requests;
        asked.Select(a => a.After).ShouldBe([null, "resp_1", "resp_2"]);
        asked[2].Kinds.ShouldBe(["message"]);
    }

    [Fact]
    public async Task TheLineIsOpened_AsTheHouseholdsPlan_ForThisConversation()
    {
        using var client = Client();

        await SayAsync(client, Talk("hi"));

        var asked = _openAi.Requests.ShouldHaveSingleItem();
        asked.Authorization.ShouldBe("Bearer token-1");
        asked.Session.ShouldBe("conv-1");
        asked.Body["type"]!.GetValue<string>().ShouldBe("response.create");
        asked.Body["model"]!.GetValue<string>().ShouldBe("gpt-6-luna");
        asked.Body["store"]!.GetValue<bool>().ShouldBeFalse();
    }

    // What came before no longer reads as it did: a picture left view, or a summary stands for it.
    [Fact]
    public async Task AConversationThatChangedBeforeItsEnd_IsSentWhole()
    {
        using var client = Client();
        var talk = Talk("look at this", _picture);
        await SayAsync(client, talk);

        talk[0] = new ChatMessage(ChatRole.User, "look at this [no longer in view]");
        talk.Add(new ChatMessage(ChatRole.User, "and now?"));
        await SayAsync(client, talk);
        talk.Add(new ChatMessage(ChatRole.User, "still there?"));
        await SayAsync(client, talk);

        var asked = _openAi.Requests;
        asked.Select(a => a.After).ShouldBe([null, null, "resp_2"]);
        asked[1].Held.Count.ShouldBe(3);
        _log.Entries.ShouldContain(e => e.Level == LogLevel.Information && e.Message.Contains("sent whole"));
    }

    // Another effort, another set of tools: what the last answer was made under is not carried on from.
    [Fact]
    public async Task ARequestAskedAnotherWay_IsSentWhole()
    {
        using var client = Client();
        var talk = Talk("hi");
        await SayAsync(client, talk, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low } });
        talk.Add(new ChatMessage(ChatRole.User, "again"));

        await SayAsync(client, talk, new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.High } });

        _openAi.Requests.Select(a => a.After).ShouldBe([null, null]);
    }

    // The deadline and the time are each request's own, so they come after what is new, every time.
    [Fact]
    public async Task APersistentTurn_IsToldItsDeadlineAndTheTimeAgain_AfterWhatIsNew()
    {
        using var client = Client(Astra);
        var options = new ChatOptions
        {
            AdditionalProperties = new() { [OpenRouterRequestOptions.ExactReasoningEffortKey] = AgentConfigPatch.PersistentEffort }
        };
        var talk = Talk("hi");
        await SayAsync(client, talk, options);
        talk.Add(new ChatMessage(ChatRole.User, "again"));
        _clock.Advance(TimeSpan.FromMinutes(3));

        await SayAsync(client, talk, options);

        var asked = _openAi.Requests;
        asked[1].After.ShouldBe("resp_1");
        asked[1].Body["input"]!.AsArray().Select(i => i!["role"]!.GetValue<string>()).ShouldBe(["user", "developer", "developer"]);
        asked[1].Body["input"]![2]!.ToJsonString().ShouldContain("12:03");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALineOrAnAnswerOpenAiNoLongerHolds_IsReplaced_AndTheConversationSentWholeOnce(bool closed)
    {
        using var client = Client();
        var talk = Talk("hi");
        _openAi.Answers = _ => FakeOpenAiSocket.Said("ok") with { ThenCloses = closed };
        await SayAsync(client, talk);
        _openAi.Forgets = !closed;
        talk.Add(new ChatMessage(ChatRole.User, "again"));

        (await SayAsync(client, talk)).ShouldBe("ok");

        _openAi.Lines.ShouldBe(2);
        _openAi.Requests.Select(a => (a.By, a.After, a.Held.Count)).ShouldBe([("socket", null, 1), ("socket", null, 3)]);
    }

    // A socket is a faster way to the same plan, so where none opens the request goes as it did without one.
    [Fact]
    public async Task WhereNoSocketOpens_ThePlanIsAskedWithoutOne_AndNotTriedAgainForAWhile()
    {
        using var client = Client();
        var tried = 0;
        _openAi.Refuses = _ => { tried++; return HttpStatusCode.Forbidden; };

        await SayAsync(client, Talk("hi"));
        await SayAsync(client, Talk("hi"));
        tried.ShouldBe(1);
        _clock.Advance(TimeSpan.FromMinutes(6));
        _openAi.Refuses = _ => null;
        await SayAsync(client, Talk("hi"));

        _openAi.Requests.Select(a => a.By).ShouldBe(["plan", "plan", "socket"]);
        _log.Entries.ShouldContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ALineThatClosesOnTheRequestItself_IsNotAskedAgain_AndThePlanIsWithoutOne()
    {
        using var client = Client();
        _openAi.Answers = asked => asked.By == "socket" ? new([], [], ThenCloses: true) : FakeOpenAiSocket.Said("ok");

        (await SayAsync(client, Talk("hi"))).ShouldBe("ok");

        _openAi.Requests.Select(a => a.By).ShouldBe(["socket", "plan"]);
    }

    [Fact]
    public async Task ATokenTheLineIsRefusedOver_IsReplacedOnce()
    {
        using var client = Client();
        _openAi.Refuses = authorization => authorization == "Bearer token-1" ? HttpStatusCode.Unauthorized : null;

        (await SayAsync(client, Talk("hi"))).ShouldBe("ok");

        _openAi.Requests.ShouldHaveSingleItem().Authorization.ShouldBe("Bearer token-2");
    }

    [Fact]
    public async Task APlanAtItsLimit_ToldOnTheSocket_LeavesTheCallToOpenRouter()
    {
        using var client = Client();
        _openAi.Answers = asked => asked.By == "socket" ? Refused(429, "subscription_sharing_usage_limit_exceeded") : FakeOpenAiSocket.Said("ok");

        (await SayAsync(client, Talk("hi"))).ShouldBe("ok");
        await SayAsync(client, Talk("hi"));

        _openAi.Requests.Select(a => a.By).ShouldBe(["socket", "openrouter", "openrouter"]);
    }

    // The answer is still being written there, and nothing but hanging up ends it.
    [Fact]
    public async Task AnAnswerStoppedHalfway_EndsItsLine_AndTheNextRequestIsWhole()
    {
        using var client = Client();
        var talk = Talk("hi");
        _openAi.Answers = _ => new([], [
            """{"type":"response.created","response":{"id":"resp_9","object":"response","created_at":1788300608,"status":"in_progress","model":"m","output":[]}}""",
            """{"type":"response.output_text.delta","item_id":"msg_1","output_index":0,"content_index":0,"delta":"Once"}"""]);
        await foreach (var update in client.GetStreamingResponseAsync(talk))
        {
            if (update.Text.Length > 0)
            {
                break;
            }
        }

        _openAi.Answers = _ => FakeOpenAiSocket.Said("ok");
        (await SayAsync(client, talk)).ShouldBe("ok");

        _openAi.Requests.Select(a => (a.Line, a.After)).ShouldBe([(1, null), (2, null)]);
        await Eventually.Until(() => _openAi.Open == 1, "the stopped line is closed");
    }

    // OpenAI hangs up in the middle of an answer now and then. The plan holds the conversation, so it is the plan
    // that is asked for the rest, over another line.
    [Fact]
    public async Task AnAnswerOpenAiHangsUpOn_IsCarriedOnOverAnotherLine()
    {
        using var client = Client();
        var talk = Talk("a story");
        _openAi.Answers = asked => asked.Line == 1 ? _hungUpOn : FakeOpenAiSocket.Said(" upon a time");

        (await SayAsync(client, talk)).ShouldBe("Once upon a time");

        talk.Count.ShouldBe(2);
        _openAi.Requests.Select(a => (a.By, a.Line, a.After)).ShouldBe([("socket", 1, null), ("socket", 2, null)]);
        var rest = _openAi.Requests[1].Held;
        rest.Count.ShouldBe(3);
        rest[1].ToJsonString().ShouldContain("Once");
        rest[2].ToJsonString().ShouldContain("exactly where it stopped");
    }

    // Before a word of it, and to a household with a key: OpenRouter would read the whole conversation uncached.
    [Fact]
    public async Task AnAnswerOpenAiHangsUpOnBeforeAWord_IsAskedOfThePlanAgain()
    {
        using var client = Client();
        _openAi.Answers = asked => asked.Line == 1 ? _hungUpOn with { Events = [_hungUpOn.Events![0]] } : FakeOpenAiSocket.Said("ok");

        (await SayAsync(client, Talk("hi"))).ShouldBe("ok");

        _openAi.Requests.Select(a => (a.By, a.Line)).ShouldBe([("socket", 1), ("socket", 2)]);
    }

    [Fact]
    public async Task AnAnswerAlwaysHungUpOnBeforeAWord_IsOpenRouters()
    {
        using var client = Client();
        _openAi.Answers = asked => asked.By == "openrouter" ? FakeOpenAiSocket.Said("ok") : _hungUpOn with { Events = [_hungUpOn.Events![0]] };

        (await SayAsync(client, Talk("hi"))).ShouldBe("ok");

        _openAi.Requests.Select(a => a.By).ShouldBe(["socket", "socket", "openrouter"]);
    }

    // The plan ends between the two: OpenRouter is sent what it has room for, and still only the rest is asked for.
    [Fact]
    public async Task WhereThePlanStandsAsideFromTheRest_OpenRouterCarriesItOn_AndNothingIsSaidTwice()
    {
        using var client = Client();
        List<ChatMessage> talk = [.. Talk("look at these"), .. Enumerable.Range(0, 5).SelectMany(round => Read($"call-{round}"))];
        _openAi.Answers = asked => asked.By == "openrouter" ? FakeOpenAiSocket.Said(" upon a time")
            : asked.Line == 1 ? _hungUpOn
            : Refused(429, "subscription_sharing_usage_limit_exceeded");

        (await SayAsync(client, talk, _inConversation)).ShouldBe("Once upon a time");

        _openAi.Requests.Select(a => (a.By, PicturesIn(a.Held))).ShouldBe([("socket", 5), ("socket", 5), ("openrouter", 1)]);
        _openAi.Requests[^1].Held[^2].ToJsonString().ShouldContain("Once");
    }

    [Fact]
    public async Task ASummaryOpenAiHangsUpOn_IsAskedForOnceMore_Whole()
    {
        var kept = new Compactions();
        using var client = Client(summaries: new ConversationSummaries(kept, "conv-1", _ => null));
        var summary = "SUMMARY: " + new string('s', 400);
        _openAi.Answers = asked => asked.Line == 1 ? _hungUpOn : FakeOpenAiSocket.Said(summary);

        await SayAsync(client, [.. Talk(new string('x', 8_000)), new(ChatRole.Assistant, "I see."), SummaryAsk()], _inConversation);

        kept.Written.ShouldHaveSingleItem().Summary.ShouldBe(summary);
        _openAi.Requests.Select(a => (a.By, a.Held.Count)).ShouldBe([("socket", 3), ("socket", 3)]);
    }

    // OpenAI says at once that it has begun, and nothing more while the model thinks, which over a long
    // conversation outlasts what a turn's answer is waited on for.
    [Fact]
    public async Task ASummaryThoughtOverForLongerThanATurnIsWaitedOn_IsWaitedFor()
    {
        var kept = new Compactions();
        using var client = Client(summaries: new ConversationSummaries(kept, "conv-1", _ => null), answerWithin: TimeSpan.FromMilliseconds(500));
        var summary = "SUMMARY: " + new string('s', 400);
        _openAi.Answers = _ => FakeOpenAiSocket.Said(summary) with { ThinksFor = TimeSpan.FromMilliseconds(1500) };

        await SayAsync(client, [.. Talk(new string('x', 8_000)), new(ChatRole.Assistant, "I see."), SummaryAsk()], _inConversation);

        kept.Written.ShouldHaveSingleItem().Summary.ShouldBe(summary);
        _openAi.Requests.Select(a => a.By).ShouldBe(["socket"]);
    }

    // A failure may be told twice, as an error and as the answer's own end. Whatever is left unread of one answer is
    // read as the next one's, and every answer after is the one before it: on prod a conversation's summary was
    // written into the chat as the reply, and ended the turn (2026-12-29).
    [Fact]
    public async Task ASummaryThatFailsPartWay_ToldTwice_LeavesTheTurnItsOwnAnswer()
    {
        var kept = new Compactions();
        using var client = Client(summaries: new ConversationSummaries(kept, "conv-1", _ => 1_000));
        List<ChatMessage> talk = [.. Talk(new string('x', 8_000)), .. Read("call-1")];
        var summary = "SUMMARY: " + new string('s', 400);
        var asks = 0;
        _openAi.Answers = asked => !asked.Held[^1].ToJsonString().Contains("grown too long") ? FakeOpenAiSocket.Said("Done.")
            : ++asks == 1 ? _failedPartWay
            : FakeOpenAiSocket.Said(summary);

        (await SayAsync(client, talk, _inConversation)).ShouldBe("Done.");

        kept.Written[^1].Summary.ShouldBe(summary);
        _openAi.Requests.Select(a => (a.By, a.Line)).ShouldBe([("socket", 1), ("socket", 2), ("socket", 2)]);
    }

    [Fact]
    public async Task ARefusalToldTwice_IsNotTheNextRequestsAnswer()
    {
        using var client = Client();
        _openAi.Answers = asked => asked.By == "openrouter" ? FakeOpenAiSocket.Said("instead")
            : asked.Line == 1 ? new([], [Refused(400, "invalid_prompt").Events![0], _failedPartWay.Events![^1]])
            : FakeOpenAiSocket.Said("ok");
        (await SayAsync(client, Talk("hi"))).ShouldBe("instead");

        (await SayAsync(client, Talk("again"))).ShouldBe("ok");

        _openAi.Requests.Select(a => (a.By, a.Line)).ShouldBe([("socket", 1), ("openrouter", 0), ("socket", 2)]);
    }

    private static readonly Answer _failedPartWay = new([], [
        """{"type":"response.created","response":{"id":"resp_9","object":"response","created_at":1788300608,"status":"in_progress","model":"m","output":[]}}""",
        """{"type":"response.output_text.delta","item_id":"msg_1","output_index":0,"content_index":0,"delta":"Once"}""",
        """{"type":"error","code":"invalid_prompt","message":"Invalid prompt: your prompt was flagged.","param":null,"sequence_number":2}""",
        """{"type":"response.failed","response":{"id":"resp_9","object":"response","created_at":1788300608,"status":"failed","model":"m","output":[],"error":{"code":"invalid_prompt","message":"Invalid prompt: your prompt was flagged."}}}"""]);

    private static ChatMessage SummaryAsk()
    {
        var ask = new ChatMessage(ChatRole.User, "/compact");
        ask.MarkCompaction();
        ask.SetEntryId("ask-1");
        return ask;
    }

    private static readonly Answer _hungUpOn = new([], [
        """{"type":"response.created","response":{"id":"resp_9","object":"response","created_at":1788300608,"status":"in_progress","model":"m","output":[]}}""",
        """{"type":"response.output_text.delta","item_id":"msg_1","output_index":0,"content_index":0,"delta":"Once"}"""], ThenCloses: true);

    // One answer at a time is what a line's conversation is: whoever asks meanwhile goes beside it.
    [Fact]
    public async Task ARequestMadeWhileAnotherIsAnswered_GoesWithoutTheLine()
    {
        using var client = Client();
        await using var first = client.GetStreamingResponseAsync(Talk("hi")).GetAsyncEnumerator();
        await first.MoveNextAsync();

        (await SayAsync(client, Talk("and me"))).ShouldBe("ok");

        _openAi.Requests.Select(a => a.By).ShouldBe(["socket", "plan"]);
    }

    [Fact]
    public async Task ARequestLongerThanTheLineTakes_GoesWithoutIt()
    {
        using var client = Client();
        _openAi.LongestMessage = 100_000;

        (await SayAsync(client, Talk("look", _picture))).ShouldBe("ok");

        _openAi.Requests.ShouldHaveSingleItem().By.ShouldBe("plan");
    }

    // Memory's and any other call of no conversation: nothing follows it that would carry on from it.
    [Fact]
    public async Task ACallOfNoConversation_OpensNoLine()
    {
        using var client = Client(sessionId: null);

        await SayAsync(client, Talk("hi"));

        _openAi.Requests.ShouldHaveSingleItem().By.ShouldBe("plan");
    }

    [Fact]
    public async Task ALineNobodyUses_IsClosed_AndAnotherOpenedForTheNextRequest()
    {
        using var client = Client();
        var talk = Talk("hi");
        await SayAsync(client, talk);
        _clock.Advance(TimeSpan.FromMinutes(31));
        await Eventually.Until(() => _openAi.Open == 0, "the idle line is closed");

        talk.Add(new ChatMessage(ChatRole.User, "again"));
        await SayAsync(client, talk);

        _openAi.Requests.Select(a => (a.Line, a.After)).ShouldBe([(1, null), (2, null)]);
    }

    [Fact]
    public async Task TheClientsEnd_IsItsLines()
    {
        var client = Client();
        await SayAsync(client, Talk("hi"));
        _openAi.Open.ShouldBe(1);

        client.Dispose();

        await Eventually.Until(() => _openAi.Open == 0, "the line is closed with its client");
    }

    // Two pictures wherever each request uploads them all, and ten over the plan's line.
    private static readonly MediaLimits _limits = new()
    {
        Pictures = 1,
        ByVendor = new Dictionary<string, MediaLimits> { ["openai"] = new() { Pictures = 2 } },
        OnChatGptPlan = new MediaLimits { Pictures = 10 }
    };

    [Fact]
    public async Task OnThePlansLine_AConversationKeepsWhatThePlanHasRoomFor()
    {
        using var client = Client();
        var talk = Talk("look at these");

        foreach (var round in Enumerable.Range(0, 5))
        {
            await SayAsync(client, talk, _inConversation);
            talk.AddRange(Read($"call-{round}"));
        }

        await SayAsync(client, talk, _inConversation);

        var asked = _openAi.Requests;
        asked.ShouldAllBe(a => a.By == "socket");
        asked.Skip(1).ShouldAllBe(a => a.After != null);
        PicturesIn(asked[^1].Held).ShouldBe(5);
    }

    // What the plan does not take after all is uploaded whole to a host with room for less of it: asked there
    // as a model of that vendor is, never sent what was meant for the plan.
    [Theory]
    [InlineData(429, "subscription_sharing_usage_limit_exceeded")]
    [InlineData(500, "server_error")]
    public async Task WhereThePlanStandsAside_OpenRouterIsAskedWithWhatItHasRoomFor(int status, string code)
    {
        using var client = Client();
        List<ChatMessage> talk = [.. Talk("look at these"), .. Enumerable.Range(0, 5).SelectMany(round => Read($"call-{round}"))];
        _openAi.Answers = asked => asked.By == "openrouter" ? FakeOpenAiSocket.Said("ok") : Refused(status, code);

        (await SayAsync(client, talk, _inConversation)).ShouldBe("ok");

        _openAi.Requests.Select(a => (a.By, PicturesIn(a.Held))).ShouldBe([("socket", 5), ("openrouter", 1)]);
    }

    // Its last try's word, though the tries before it went silent.
    [Fact]
    public async Task WhereAPlanGoneSilentStandsAside_OpenRouterIsAskedWithWhatItHasRoomFor()
    {
        using var client = Client(answerWithin: TimeSpan.FromMilliseconds(500));
        List<ChatMessage> talk = [.. Talk("look at these"), .. Enumerable.Range(0, 5).SelectMany(round => Read($"call-{round}"))];
        _openAi.Answers = asked => asked.By == "openrouter"
            ? FakeOpenAiSocket.Said("ok")
            : FakeOpenAiSocket.Said("late") with { ThinksFor = TimeSpan.FromMinutes(1) };

        (await SayAsync(client, talk, _inConversation)).ShouldBe("ok");

        _openAi.Requests.Select(a => (a.By, PicturesIn(a.Held))).ShouldBe([("socket", 5), ("socket", 5), ("openrouter", 1)]);
    }

    // Known beforehand, it is asked there at once, and holds on to the prompt cached there.
    [Fact]
    public async Task WhileThePlanIsLeftAlone_AConversationIsHeldToItsVendorsLimits()
    {
        using var client = Client();
        List<ChatMessage> talk = [.. Talk("look at these"), .. Enumerable.Range(0, 5).SelectMany(round => Read($"call-{round}"))];
        _openAi.Answers = asked => asked.By == "openrouter" ? FakeOpenAiSocket.Said("ok") : Refused(429, "subscription_sharing_usage_limit_exceeded");
        await SayAsync(client, talk, _inConversation);
        talk.Add(new ChatMessage(ChatRole.User, "and?"));

        await SayAsync(client, talk, _inConversation);

        _openAi.Requests.Select(a => (a.By, PicturesIn(a.Held))).ShouldBe([("socket", 5), ("openrouter", 1), ("openrouter", 1)]);
    }

    // A summary is asked with all its conversation shows, and one the plan stands aside from is made again too.
    [Fact]
    public async Task WhereThePlanStandsAsideFromASummary_OpenRouterWritesItOfWhatItHasRoomFor()
    {
        var kept = new Compactions();
        using var client = Client(summaries: new ConversationSummaries(kept, "conv-1", _ => null));
        List<ChatMessage> talk = [.. Talk(new string('x', 8_000)), .. Enumerable.Range(0, 5).SelectMany(round => Read($"call-{round}")), SummaryAsk()];
        var summary = "SUMMARY: " + new string('s', 400);
        _openAi.Answers = asked => asked.By == "openrouter" ? FakeOpenAiSocket.Said(summary) : Refused(500, "server_error");

        await SayAsync(client, talk, _inConversation);

        _openAi.Requests.Select(a => (a.By, PicturesIn(a.Held))).ShouldBe([("socket", 5), ("openrouter", 1)]);
        kept.Written.ShouldHaveSingleItem().Summary.ShouldBe(summary);
    }

    private sealed class Compactions : IConversationCompactions
    {
        public List<ConversationCompaction> Written { get; } = [];

        public Task<ConversationCompaction?> FindAsync(string history, CancellationToken ct) => Task.FromResult(Written.LastOrDefault());

        public Task KeepAsync(string history, ConversationCompaction compaction, CancellationToken ct)
        {
            Written.Add(compaction);
            return Task.CompletedTask;
        }
    }

    private static readonly ChatOptions _inConversation = new()
    {
        AdditionalProperties = new()
        {
            [ConversationContextMeta.OptionsKey] = new ConversationContext("jonas", "conv-1", "ana", new ReplyTarget("signalr", "conv-1"))
        }
    };

    private static int PicturesIn(IReadOnlyList<JsonNode> held) => held.Sum(item => item.ToJsonString().Split("input_image").Length - 1);

    private static IEnumerable<ChatMessage> Read(string call) =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent(call, "file_read", new Dictionary<string, object?>())]),
        new(ChatRole.Tool,
        [
            new FunctionResultContent(call, FsResultContract.ToNode(new FsImageReadResult
            {
                FilePath = $"/sandbox/{call}.png", MediaType = "image/png", SizeBytes = 4, Shown = true
            }))
        ])
    ];

    private sealed class Store : IReadImageStore
    {
        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct) => Task.CompletedTask;

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult<ReadImage?>(new ReadImage { VirtualPath = callId, MediaType = "image/png", Bytes = TestPictures.Png(callId) });

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct) => Task.CompletedTask;
    }

    private OpenRouterChatClient Client(
        string model = Luna, string? sessionId = "conv-1", ConversationSummaries? summaries = null, TimeSpan? answerWithin = null) =>
        new($"{_openAi.Root}api/v1", "or-key", model, sessionId: sessionId, transportHandler: _transport, readImageStore: new Store(), mediaLimits: _limits,
            summaries: summaries, answerWithin: answerWithin,
            modelOwnEfforts: _ => [AgentConfigPatch.PersistentEffort],
            chatGptPlan: new ChatGptPlanPayment(
                Household,
                new ChatGptPlan("connection-1", [new("gpt-6-luna"), new("gpt-6.3-astra", Efforts: ["low", "high", AgentConfigPatch.PersistentEffort])]),
                _sessions, OpenRouterPays: true));

    private static List<ChatMessage> Talk(string words, byte[]? picture = null) =>
        [new(ChatRole.User, [new TextContent(words), .. picture is null ? Array.Empty<AIContent>() : [new DataContent(picture, "image/png")]])];

    private static ChatMessage Result(string callId, string words, byte[] picture) =>
        new(ChatRole.Tool, [new FunctionResultContent(callId, new List<AIContent> { new TextContent(words), new DataContent(picture, "image/png") })]);

    // Said and kept, as the agent keeps an answer for the next request: written to its history and read back.
    private static async Task<string> SayAsync(IChatClient client, List<ChatMessage> talk, ChatOptions? options = null)
    {
        var answer = (await client.GetStreamingResponseAsync(talk, options).ToListAsync()).ToChatResponse();
        talk.AddRange(ReadBack.Of(answer.Messages));
        return answer.Text;
    }

    // What of a request the model reads: its items without the names and marks only the host keeps.
    private static IReadOnlyList<string> Shown(Asked asked) =>
    [
        .. asked.Held.Select(item =>
        {
            var read = item.DeepClone().AsObject();
            foreach (var field in new[] { "id", "status", "phase", "summary" })
            {
                read.Remove(field);
            }

            if (read["arguments"] is { } arguments)
            {
                read["arguments"] = JsonNode.Parse(arguments.GetValue<string>())!.ToJsonString();
            }

            foreach (var part in (read["content"] as JsonArray ?? []).OfType<JsonObject>())
            {
                part.Remove("logprobs");
                part.Remove("annotations");
            }

            return new JsonObject(read.OrderBy(f => f.Key).Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone()))).ToJsonString();
        })
    ];

    private sealed class Tokens : IChatGptPlanTokens
    {
        private readonly ConcurrentQueue<string?> _asked = new();

        public Task<ChatGptPlanToken?> ChatGptPlanTokenAsync(string householdId, string? refused, CancellationToken ct)
        {
            _asked.Enqueue(refused);
            return Task.FromResult<ChatGptPlanToken?>(new ChatGptPlanToken("connection-1", $"token-{_asked.Count}", 36_000));
        }
    }
}
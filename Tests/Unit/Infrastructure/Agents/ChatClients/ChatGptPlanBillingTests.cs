using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Household;
using Domain.Exceptions;
using Domain.Extensions;
using Domain.Monitor;
using Domain.Prompts;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// Who a call is billed to, through the agent's own client with both providers faked at the transport:
// a model the household's ChatGPT plan serves goes to OpenAI on the plan, written as OpenAI takes it,
// and to OpenRouter as it ever was when the plan does not take it.
public sealed class ChatGptPlanBillingTests
{
    private const string Household = "0123456789abcdef0123456789abcdef";
    private const string Luna = "openai/gpt-6-luna";
    private const string Astra = "openai/gpt-6.3-astra";
    private const string LimitReached = "subscription_sharing_usage_limit_exceeded";

    private readonly Wire _wire = new();
    private readonly WaitlessClock _waits = new();
    private readonly Tokens _tokens = new();
    private readonly Kept _kept = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
    private readonly RecordingLogger<ChatGptPlanSessions> _log = new();
    private readonly ChatGptPlanSessions _sessions;

    public ChatGptPlanBillingTests() =>
        _sessions = new ChatGptPlanSessions(_tokens, new ChatGptPlanOptions { ApiUrl = "https://openai.test/v1/" }, _clock, _log);

    [Fact]
    public async Task AModelThePlanServes_IsAskedOfOpenAi_OnThePlan()
    {
        (await SayAsync(Client())).ShouldBe("ok");

        var sent = _wire.Sent.ShouldHaveSingleItem();
        sent.Address.ShouldBe("https://openai.test/v1/responses");
        sent.Authorization.ShouldBe("Bearer token-1");
        sent.Body["model"]!.GetValue<string>().ShouldBe("gpt-6-luna");
    }

    [Fact]
    public async Task AModelThePlanDoesNotServe_IsAskedOfOpenRouter()
    {
        await SayAsync(Client("z-ai/glm-5.2"));

        var sent = _wire.Sent.ShouldHaveSingleItem();
        sent.Address.ShouldStartWith("https://openrouter.test/");
        sent.Authorization.ShouldBe("Bearer or-key");
        _tokens.Asked.ShouldBeEmpty();
    }

    // What OpenAI refuses on a plan: anything stored, sampling, caps and OpenRouter's own fields, a
    // system item, and function tools at the top level.
    [Fact]
    public async Task ThePlansRequest_SaysOnlyWhatOpenAiTakesOnAPlan()
    {
        await Client(sessionId: "conv-1").GetStreamingResponseAsync(
            [new(ChatRole.System, "You are Jonas."), new(ChatRole.User, "hi")],
            new ChatOptions
            {
                Temperature = 0.2f, TopP = 0.5f, MaxOutputTokens = 100, ToolMode = ChatToolMode.Auto,
                Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Medium },
                Tools = [AIFunctionFactory.Create(() => "x", "look", "Looks.")]
            }).ToListAsync();

        var body = _wire.Sent.ShouldHaveSingleItem().Body;
        string[] refused =
        [
            "temperature", "top_p", "max_output_tokens", "provider", "session_id", "usage", "user", "metadata", "truncation",
            "previous_response_id", "tools"
        ];
        body.Select(field => field.Key).Intersect(refused).ShouldBeEmpty(body.ToJsonString());
        body["store"]!.GetValue<bool>().ShouldBeFalse();
        body["stream"]!.GetValue<bool>().ShouldBeTrue();
        body["include"]!.AsArray().Select(i => i!.GetValue<string>()).ShouldContain("reasoning.encrypted_content");
        body["prompt_cache_key"]!.GetValue<string>().ShouldBe("conv-1");

        var input = body["input"]!.AsArray().Select(i => i!.AsObject()).ToList();
        input[0]["type"]!.GetValue<string>().ShouldBe("additional_tools");
        input[0]["tools"]!.AsArray().ShouldHaveSingleItem()!["name"]!.GetValue<string>().ShouldBe("look");
        input.Select(i => i["role"]?.GetValue<string>()).ShouldNotContain("system");
        body.ToJsonString().ShouldContain("You are Jonas.");
    }

    // OpenAI reads `instructions` after the conversation on a model from GPT-6.2 on, and caches none of
    // them; said as the developer's, ahead of it, they are cached with the tools before them.
    [Fact]
    public async Task ThePlansInstructions_AreSaidAheadOfTheConversation_ToAModelThatReadsTheFieldAfterIt()
    {
        var options = new ChatOptions { Instructions = "You are Jonas.", Tools = [AIFunctionFactory.Create(() => "x", "look", "Looks.")] };

        await Client(Astra).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options).ToListAsync();
        await Client().GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options).ToListAsync();

        _wire.Hosts.ShouldBe(["openai.test", "openai.test"]);
        var astra = _wire.Sent[0].Body;
        astra.ContainsKey("instructions").ShouldBeFalse();
        astra["input"]![0]!["type"]!.GetValue<string>().ShouldBe("additional_tools");
        Said(astra).ShouldBe([("developer", "You are Jonas."), ("user", "hi")]);

        var luna = _wire.Sent[1].Body;
        luna["instructions"]!.GetValue<string>().ShouldBe("You are Jonas.");
        Said(luna).ShouldBe([("user", "hi")]);
    }

    // What keeps a conversation's calls with the prompt OpenAI cached of it. Without the header 1% to 12%
    // of what was sent came from the cache, where OpenRouter gave 84% (prod, 2026-12-13).
    [Theory]
    [InlineData("jonas:conv-1", "jonas:conv-1")]
    [InlineData(null, null)]
    public async Task AConversationsCalls_NameItInTheSessionHeader(string? sessionId, string? header)
    {
        await SayAsync(Client(sessionId: sessionId));

        var sent = _wire.Sent.ShouldHaveSingleItem();
        sent.Session.ShouldBe(header);
        sent.Body["prompt_cache_key"]?.GetValue<string>().ShouldBe(header);
    }

    // The nearest effort the plan's model takes, so a plan that offers fewer still answers.
    [Fact]
    public async Task AnEffortThePlansModelDoesNotTake_IsAskedAsTheNearestItDoes()
    {
        await Client(efforts: ["low", "medium"]).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")],
            new ChatOptions { Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh } }).ToListAsync();

        _wire.Sent.ShouldHaveSingleItem().Body["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("medium");
    }

    // Persistent reasoning on a plan is an effort of its own, which OpenAI lists as `persistent` and
    // takes as `disabled` (probed 2026-12-14; what Codex sends). The deadline and the clock OpenRouter
    // is sent are refused there.
    [Fact]
    public async Task PersistentReasoning_IsAskedOfThePlanThatListsIt_AsOpenAiCallsItThere()
    {
        await Client(efforts: ["low", "max", "persistent"], ownEfforts: ["persistent"])
            .GetStreamingResponseAsync([Persistently("hi")], Persistent()).ToListAsync();

        var body = _wire.Sent.ShouldHaveSingleItem().Body;
        _wire.Hosts.ShouldBe(["openai.test"]);
        body["reasoning"]!.ToJsonString().ShouldBe("""{"effort":"disabled","summary":"concise"}""");
        body.ContainsKey("tools").ShouldBeFalse();
        body["input"]!.AsArray().Select(i => i!["type"]?.GetValue<string>()).ShouldBe(["message", "message", "message", "message"]);
    }

    // The plan keeps no deadline and no clock of its own (it refuses both), so the host says them, as
    // the developer's and in Codex's words, last: after everything the conversation holds, where a
    // deadline that moves on and a time that is never the same leave what the plan cached of it alone.
    // Ahead of the turn's message the deadline changed in place when it moved on, and everything
    // after it was sent again as new.
    [Fact]
    public async Task APersistentTurn_OnAPlan_IsToldItsDeadlineAndTheTimeLast()
    {
        var client = Client(efforts: ["persistent"], ownEfforts: ["persistent"]);
        List<ChatMessage> messages = [new(ChatRole.User, "hello"), new(ChatRole.Assistant, "Hello!"), Persistently("take your time")];

        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();
        _clock.Advance(TimeSpan.FromHours(13));
        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        var first = Said(_wire.Sent[0].Body);
        first.Select(m => m.Role).ShouldBe(["user", "assistant", "user", "user", "developer", "developer"]);
        first[3].Text.ShouldBe("take your time");
        first[4].Text.ShouldEndWith("The task deadline is 2026-12-14 12:00:00 UTC.");
        first[5].Text.ShouldBe("<current_time_reminder>It is 2026-12-13 12:00:00 UTC.</current_time_reminder>");

        // It never binds: a turn still running half a day on is given the next, and nothing before it moved.
        var later = Said(_wire.Sent[1].Body);
        later.Take(4).ShouldBe(first.Take(4));
        later[4].Text.ShouldEndWith("The task deadline is 2026-12-15 00:00:00 UTC.");
        later[5].Text.ShouldBe("<current_time_reminder>It is 2026-12-14 01:00:00 UTC.</current_time_reminder>");
    }

    // OpenAI's own API keeps the deadline and the clock itself, so a call OpenRouter takes says neither
    // a second time; a turn at a fixed effort has none to be told.
    [Fact]
    public async Task TheDeadlineAndTheTime_AreThePlansAlone()
    {
        await SayAsync(Client(efforts: ["persistent"], ownEfforts: ["persistent"]));
        _wire.OpenAi = _ => Refused(HttpStatusCode.TooManyRequests, LimitReached);
        await Client(efforts: ["persistent"], ownEfforts: ["persistent"], connection: "connection-2")
            .GetStreamingResponseAsync([Persistently("hi")], Persistent()).ToListAsync();

        _wire.Hosts.ShouldBe(["openai.test", "openai.test", "openrouter.test"]);
        _wire.Sent[0].Body.ToJsonString().ShouldNotContain("current_time_reminder");
        _wire.Sent[0].Body.ToJsonString().ShouldNotContain("task deadline");
        _wire.Sent[2].Body.ToJsonString().ShouldNotContain("current_time_reminder");
        _wire.Sent[2].Body.ToJsonString().ShouldNotContain("task deadline");
        _wire.Sent[2].Body.ToJsonString().ShouldContain("PERSISTENT MODE");
    }

    private static List<(string Role, string Text)> Said(JsonObject body) =>
    [
        .. body["input"]!.AsArray()
            .Where(i => i!["type"]?.GetValue<string>() == "message")
            .Select(i => (i!["role"]!.GetValue<string>(), i["content"]![0]!["text"]!.GetValue<string>()))
    ];

    [Fact]
    public async Task PersistentReasoning_OnAPlanThatDoesNotListIt_IsAskedAsTheMostItTakes()
    {
        await Client(efforts: ["low", "medium", "max"], ownEfforts: ["persistent"])
            .GetStreamingResponseAsync([Persistently("hi")], Persistent()).ToListAsync();

        _wire.Sent.ShouldHaveSingleItem().Body["reasoning"]!["effort"]!.GetValue<string>().ShouldBe("max");
    }

    // What the plan does not take goes to OpenRouter as OpenRouter takes it, not as the plan was asked.
    [Fact]
    public async Task PersistentReasoning_ThePlanRefuses_IsAskedOfOpenRouterWithADeadline()
    {
        _wire.OpenAi = _ => Refused(HttpStatusCode.TooManyRequests, LimitReached);

        await Client(efforts: ["persistent"], ownEfforts: ["persistent"])
            .GetStreamingResponseAsync([Persistently("hi")], Persistent()).ToListAsync();

        _wire.Hosts.ShouldBe(["openai.test", "openrouter.test"]);
        var reasoning = _wire.Sent[^1].Body["reasoning"]!.AsObject();
        reasoning["experimental"]!["persistent"]!["deadline"]!.GetValue<string>().ShouldBe("24h");
        reasoning.ContainsKey("effort").ShouldBeFalse();
    }

    // A turn's message as the agent keeps it where the turn is asked at this effort: with its name,
    // beside the model.
    private static ChatMessage Persistently(string text)
    {
        var message = new ChatMessage(ChatRole.User, text);
        message.SetModel(Luna);
        message.SetExactEffort(AgentConfigPatch.PersistentEffort);
        return message;
    }

    private static ChatOptions Persistent() => new()
    {
        Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh, Output = ReasoningOutput.Summary },
        AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [OpenRouterRequestOptions.ExactReasoningEffortKey] = AgentConfigPatch.PersistentEffort
        }
    };

    [Fact]
    public async Task ALongRequest_GoesToOpenAiCompressed()
    {
        await SayAsync(Client(), new string('a', 700_000));

        var sent = _wire.Sent.ShouldHaveSingleItem();
        sent.Encoding.ShouldBe("zstd");
        sent.Body.ToJsonString().ShouldContain(new string('a', 700_000));
    }

    // The plan's limit, however it is told, sends the call to OpenRouter; and the plan is then left
    // alone a while, by every client of the household.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlanAtItsLimit_LeavesTheCallToOpenRouter_AndIsNotAskedAgainForAWhile(bool inTheStream)
    {
        _wire.OpenAi = _ => inTheStream ? Failed(LimitReached) : Refused(HttpStatusCode.TooManyRequests, LimitReached);

        (await SayAsync(Client())).ShouldBe("ok");
        (await SayAsync(Client())).ShouldBe("ok");

        _wire.Hosts.ShouldBe(["openai.test", "openrouter.test", "openrouter.test"]);
        _wire.Sent[1].Body["model"]!.GetValue<string>().ShouldBe(Luna);

        _clock.Advance(TimeSpan.FromMinutes(6));
        _wire.OpenAi = _ => Ok();
        await SayAsync(Client());
        _wire.Hosts[^1].ShouldBe("openai.test");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "subscription_sharing_unsupported_capability")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "subscription_sharing_usage_unavailable")]
    [InlineData(HttpStatusCode.Forbidden, null)]
    public async Task AnythingElseThePlanRefuses_IsAskedOfOpenRouter(HttpStatusCode status, string? code)
    {
        _wire.OpenAi = _ => Refused(status, code);

        (await SayAsync(Client())).ShouldBe("ok");

        _wire.Hosts.ShouldBe(["openai.test", "openrouter.test"]);
    }

    [Fact]
    public async Task OpenAiOutOfReach_IsAskedOfOpenRouter()
    {
        _wire.OpenAi = _ => throw new HttpRequestException("no route");

        (await SayAsync(Client())).ShouldBe("ok");

        _wire.Hosts.ShouldBe(["openai.test", "openrouter.test"]);
    }

    // A plan that says it has begun and no more is waited on twice: the wait runs out on the whole request, which
    // hid from here that it was the plan's to lose, and it was asked four times over and OpenRouter never
    // (user's decision, 2026-12-27).
    [Fact]
    public async Task APlanSilentTwiceBeforeAWord_IsAskedOfOpenRouter()
    {
        _wire.OpenAi = _ => Silent();

        (await SayAsync(Client(answerWithin: TimeSpan.FromMilliseconds(500)))).ShouldBe("ok");

        _wire.Hosts.ShouldBe(["openai.test", "openai.test", "openrouter.test"]);
    }

    [Fact]
    public async Task WithOpenRouterNotAllowed_APlanSilentTwiceBeforeAWord_IsTheTurnsFailure()
    {
        _wire.OpenAi = _ => Silent();

        await Should.ThrowAsync<HostSilentException>(() =>
            SayAsync(Client(allowsOpenRouter: false, answerWithin: TimeSpan.FromMilliseconds(500))));

        _wire.Hosts.ShouldBe(["openai.test", "openai.test"]);
    }

    // The pipeline hands back every try's failure together, which read as one nobody could mend.
    [Fact]
    public async Task APlanSilentOnceAndThenAtItsLimit_IsSaidAsTheLimit()
    {
        _wire.OpenAi = _ => _wire.Sent.Count == 1 ? Silent() : Refused(HttpStatusCode.TooManyRequests, LimitReached);

        var refused = await Should.ThrowAsync<TurnRefusedException>(() =>
            SayAsync(Client(allowsOpenRouter: false, answerWithin: TimeSpan.FromMilliseconds(500))));

        refused.Message.ShouldBe(RefusalAnswers.PlanLimitReached);
    }

    // The accounts service away, or the sign-in ended since the household was read.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoTokenToBeHad_IsAskedOfOpenRouter(bool unreachable)
    {
        _tokens.Answer = _ => unreachable ? throw AccountsAway.Failure() : null;

        (await SayAsync(Client())).ShouldBe("ok");

        _wire.Hosts.ShouldBe(["openrouter.test"]);
    }

    // Nothing else pays for the call: it is made again, as one whose connection failed is.
    [Fact]
    public async Task NoTokenToBeHadJustNow_AndNothingElseToPay_IsAskedAgain()
    {
        _tokens.Answer = asked => asked == 1 ? throw AccountsAway.Failure() : new ChatGptPlanToken("connection-1", "token", 3600);

        (await SayAsync(Client(key: false))).ShouldBe("ok");

        _wire.Hosts.ShouldBe(["openai.test"]);
    }

    [Fact]
    public async Task ARefusedToken_IsReplacedOnce_AndTheCallMadeAgain()
    {
        _wire.OpenAi = sent => sent.Authorization == "Bearer token-1" ? Refused(HttpStatusCode.Unauthorized, null) : Ok();

        (await SayAsync(Client())).ShouldBe("ok");

        _wire.Sent.Select(s => s.Authorization).ShouldBe(["Bearer token-1", "Bearer token-2"]);
        _tokens.Asked.ShouldBe([null, ChatGptPlanToken.FingerprintOf("token-1")]);
    }

    [Fact]
    public async Task ATokenIsKeptWhileItLasts_AndBorrowedAgainBeforeItEnds()
    {
        await SayAsync(Client());
        await SayAsync(Client());
        _tokens.Asked.Count.ShouldBe(1);

        _clock.Advance(TimeSpan.FromSeconds(3590));
        await SayAsync(Client());

        _tokens.Asked.Count.ShouldBe(2);
    }

    // A household with no key has nobody else to ask, and is told what it can do, once: never retried.
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, LimitReached, RefusalAnswers.PlanLimitReached)]
    [InlineData(HttpStatusCode.Forbidden, "subscription_sharing_user_not_eligible", RefusalAnswers.PlanRefused)]
    [InlineData(HttpStatusCode.Forbidden, null, RefusalAnswers.PlanRefused)]
    public async Task WithNoKey_APlanThatCannotPay_IsSaidToThePerson(HttpStatusCode status, string? code, string answer)
    {
        _wire.OpenAi = _ => Refused(status, code);

        (await Should.ThrowAsync<TurnRefusedException>(() => SayAsync(Client(key: false)))).Message.ShouldBe(answer);

        _wire.Hosts.ShouldBe(["openai.test"]);
        (await Should.ThrowAsync<TurnRefusedException>(() => SayAsync(Client(key: false)))).Message.ShouldBe(answer);
        _wire.Hosts.ShouldBe(["openai.test"]);
    }

    [Fact]
    public async Task WithNoKey_AnEndedSignIn_IsSaidToThePerson()
    {
        _tokens.Answer = _ => null;

        (await Should.ThrowAsync<TurnRefusedException>(() => SayAsync(Client(key: false)))).Message.ShouldBe(RefusalAnswers.PlanRefused);

        _wire.Sent.ShouldBeEmpty();
    }

    // An owner who keeps OpenRouter from answering for OpenAI's models, though there is a key: nothing the plan
    // does not take goes there, however it is told.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithOpenRouterNotAllowed_APlanAtItsLimit_IsSaidToThePerson_AndNobodyElseIsAsked(bool inTheStream)
    {
        _wire.OpenAi = _ => inTheStream ? Failed(LimitReached) : Refused(HttpStatusCode.TooManyRequests, LimitReached);

        (await Should.ThrowAsync<TurnRefusedException>(() => SayAsync(Client(allowsOpenRouter: false)))).Message
            .ShouldBe(RefusalAnswers.PlanLimitReached);
        (await Should.ThrowAsync<TurnRefusedException>(() => SayAsync(Client(allowsOpenRouter: false)))).Message
            .ShouldBe(RefusalAnswers.PlanLimitReached);

        _wire.Hosts.ShouldBe(["openai.test"]);
    }

    [Fact]
    public async Task WithOpenRouterNotAllowed_AnEndedSignIn_IsSaidToThePerson()
    {
        _tokens.Answer = _ => null;

        (await Should.ThrowAsync<TurnRefusedException>(() => SayAsync(Client(allowsOpenRouter: false)))).Message
            .ShouldBe(RefusalAnswers.PlanRefused);

        _wire.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithOpenRouterNotAllowed_AnotherMakersModel_IsStillAskedOfIt()
    {
        (await SayAsync(Client(model: "z-ai/glm-5.3", allowsOpenRouter: false))).ShouldBe("ok");

        _wire.Hosts.ShouldBe(["openrouter.test"]);
    }

    // With somebody else to ask, they are asked; with nobody, the plan is asked again after a wait, however OpenAI
    // said it was overloaded: in the answer's stream, or by a status where no socket opens.
    [Theory]
    [InlineData(true, "an error event")]
    [InlineData(false, "a failed response")]
    [InlineData(true, "a status")]
    public async Task WithNobodyElseToAsk_AnOverloadBeforeAnyAnswer_IsWaitedOutOnThePlan(bool key, string toldAs)
    {
        _wire.OpenAi = _ => _wire.Sent.Count > 5 ? Ok() : Overloaded(toldAs);

        (await SayAsync(Client(key: key, allowsOpenRouter: false, clock: _waits))).ShouldBe("ok");

        _wire.Hosts.ShouldBe(Enumerable.Repeat("openai.test", 6));
        _waits.Waits.Select(w => w.TotalSeconds).ShouldBe([3, 6, 9, 12, 15]);
    }

    [Theory]
    [InlineData("an error event")]
    [InlineData("a failed response")]
    [InlineData("a status")]
    public async Task WithNobodyElseToAsk_AnOverloadThatLasts_IsSaidAsOpenAiSaidIt(string toldAs)
    {
        _wire.OpenAi = _ => Overloaded(toldAs);

        (await Should.ThrowAsync<AnswerFailedException>(() => SayAsync(Client(allowsOpenRouter: false, clock: _waits)))).Message.ShouldBe("no");

        _wire.Hosts.ShouldBe(Enumerable.Repeat("openai.test", 11));
    }

    // Asked for by the person, the summary is the turn, and is waited for as an answer is.
    [Fact]
    public async Task WithNobodyElseToAsk_ASummaryThePersonAskedFor_WaitsAnOverloadOut()
    {
        _wire.OpenAi = _ => _wire.Sent.Count > 4 ? Sse(Opened + Delta(_summary) + Completed()) : Overloaded("an error event");

        (await SayAsync(Summarising(allowsOpenRouter: false, clock: _waits), ASummaryAsk())).ShouldStartWith("Conversation summarised");

        _waits.Waits.Select(w => w.TotalSeconds).ShouldBe([3, 6, 9, 12]);
    }

    // What the request itself has wrong stays wrong, and is said as OpenAI said it.
    [Fact]
    public async Task WithNobodyElseToAsk_ARequestThePlanWillNotTake_IsNotRetried()
    {
        _wire.OpenAi = _ => Sse(Opened + FailedEvent("invalid_prompt", "Not that."));

        (await Should.ThrowAsync<HttpRequestException>(() => SayAsync(Client(allowsOpenRouter: false)))).Message.ShouldBe("Not that.");

        _wire.Hosts.ShouldBe(["openai.test"]);
    }

    // OpenAI's own bad moment is the client's to retry, as OpenRouter's is.
    [Fact]
    public async Task WithNoKey_AFailureThatPasses_IsRetriedOnThePlan()
    {
        var first = true;
        _wire.OpenAi = _ =>
        {
            var answer = first ? Refused(HttpStatusCode.ServiceUnavailable, "subscription_sharing_usage_unavailable") : Ok();
            first = false;
            return answer;
        };

        (await SayAsync(Client(key: false))).ShouldBe("ok");

        _wire.Hosts.ShouldBe(["openai.test", "openai.test"]);
    }

    // A failure after words were streamed is the turn's: asking elsewhere would say them twice.
    [Fact]
    public async Task ALimitReachedMidAnswer_IsNotAskedElsewhere_AndTheNextCallIs()
    {
        _wire.OpenAi = _ => Sse(Opened + Delta("half") + FailedEvent(LimitReached));

        try
        {
            await SayAsync(Client());
        }
        catch (Exception ex) when (ex is not ShouldAssertException)
        {
            // However the adapter tells it: what matters is who was asked.
        }

        _wire.Hosts.ShouldBe(["openai.test"]);
        await SayAsync(Client());
        _wire.Hosts[^1].ShouldBe("openrouter.test");
    }

    // A summary is read by nobody until it is whole, so one the plan's limit cut off is asked for again,
    // and the plan stands aside by then. The person's /compact read "the model answered in 0 characters"
    // where the limit came in the stream after it had begun to answer (2026-12-17).
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ASummaryThePlansLimitCutOff_IsAskedOfOpenRouter(bool longEnoughToBeOne, bool asAnErrorEvent)
    {
        _wire.OpenAi = _ => Sse(
            Opened + Delta(longEnoughToBeOne ? "HALF " + new string('h', 500) : "")
            + (asAnErrorEvent ? ErrorEvent(LimitReached) : FailedEvent(LimitReached)));
        _wire.OpenRouter = _ => Sse(Opened + Delta(_summary) + Completed());

        (await SayAsync(Summarising(), ASummaryAsk())).ShouldStartWith("Conversation summarised");

        _wire.Hosts.ShouldBe(["openai.test", "openrouter.test"]);
        _kept.Compaction.ShouldNotBeNull().Summary.ShouldBe(_summary);
    }

    // Nobody left to pay: the person's own ask for a summary is the turn, so it fails as any turn does
    // and is said in the words an owner can act on, the client around this one's where OpenRouter refused.
    [Fact]
    public async Task ASummaryNobodyWouldPayFor_IsTheTurnsRefusal()
    {
        _wire.OpenAi = _ => Sse(Opened + Delta("") + FailedEvent(LimitReached));
        _wire.OpenRouter = _ => Refused(HttpStatusCode.PaymentRequired, null);
        var withKey = new RefusedKeyReportingChatClient(Summarising(), Household, Mock.Of<IHouseholdKeyReports>());

        (await Should.ThrowAsync<TurnRefusedException>(() => SayAsync(withKey, ASummaryAsk()))).Message.ShouldBe(RefusalAnswers.OutOfCredit);
        _wire.Hosts.ShouldBe(["openai.test", "openrouter.test"]);

        _clock.Advance(TimeSpan.FromMinutes(6));
        (await Should.ThrowAsync<TurnRefusedException>(() => SayAsync(Summarising(key: false), ASummaryAsk()))).Message
            .ShouldBe(RefusalAnswers.PlanLimitReached);
        _kept.Compaction.ShouldBeNull();
    }

    // Any other failure told in the stream is said as the provider said it, once asking again did not help.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASummaryThatFailedInTheStream_SaysWhatTheProviderSaid(bool asAnErrorEvent)
    {
        const string why = "The server had an error.";
        _wire.OpenAi = _ => Sse(Opened + Delta("") + (asAnErrorEvent ? ErrorEvent("server_error", why) : FailedEvent("server_error", why)));

        (await SayAsync(Summarising(), ASummaryAsk())).ShouldBe(CompactionAnswers.NotSummarised(why));

        _wire.Hosts.ShouldBe(["openai.test", "openai.test"]);
        _kept.Compaction.ShouldBeNull();
    }

    // Moving pictures and sound are no input of a plan's, so they go through OpenRouter.
    [Fact]
    public async Task AVideoToSee_IsAskedOfOpenRouter()
    {
        await Client().GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, [new TextContent("look"), new DataContent(new byte[] { 1, 2 }, "video/mp4")])]).ToListAsync();

        _wire.Hosts.ShouldBe(["openrouter.test"]);
    }

    // Reasoning opens only for the account it was sealed for, and a conversation may be paid for by
    // either side at any turn: each is handed back its own and never the other's.
    [Fact]
    public async Task SealedReasoning_GoesBackOnlyToWhoSealedIt()
    {
        _wire.OpenAi = _ => Sse(ReasonedCall("plan-seal"));
        _wire.OpenRouter = _ => Sse(ReasonedCall("router-seal"));
        var byPlan = await CalledAsync(Client());
        var byOpenRouter = await CalledAsync(Client("openai/gpt-5"));
        _wire.OpenAi = _ => Ok();
        _wire.OpenRouter = _ => Ok();

        await Client().GetStreamingResponseAsync(byPlan).ToListAsync();
        SealsSent().ShouldBe(["plan-seal"]);

        await Client().GetStreamingResponseAsync(byOpenRouter).ToListAsync();
        _wire.Hosts[^1].ShouldBe("openai.test");
        SealsSent().ShouldBeEmpty();

        await Client("openai/gpt-5").GetStreamingResponseAsync(byPlan).ToListAsync();
        _wire.Hosts[^1].ShouldBe("openrouter.test");
        SealsSent().ShouldBeEmpty();
        _wire.Sent[^1].Body.ToJsonString().ShouldNotContain("plan-seal");
        _wire.Sent[^1].Body.ToJsonString().ShouldContain("call_1");

        await Client("openai/gpt-5").GetStreamingResponseAsync(byOpenRouter).ToListAsync();
        SealsSent().ShouldBe(["router-seal"]);

        // Another sign-in is another account.
        _tokens.Connection = "connection-2";
        await Client(connection: "connection-2").GetStreamingResponseAsync(byPlan).ToListAsync();
        _wire.Hosts[^1].ShouldBe("openai.test");
        SealsSent().ShouldBeEmpty();
    }

    // Signed in as somebody else, the household pays with that account from its next call, whatever time
    // the one before had left.
    [Fact]
    public async Task AnotherAccountSignedIn_PaysAtOnce()
    {
        await SayAsync(Client());

        _tokens.Connection = "connection-2";
        await SayAsync(Client(connection: "connection-2"));

        _wire.Sent.Select(s => s.Authorization).ShouldBe(["Bearer token-1", "Bearer token-2"]);
    }

    // With a key, a plan OpenAI refuses goes unseen: OpenRouter answers. The log says so and why, as a
    // warning, where a plan merely at its limit is no more than information.
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "subscription_sharing_unsupported_capability", LogLevel.Warning)]
    [InlineData(HttpStatusCode.TooManyRequests, LimitReached, LogLevel.Information)]
    public async Task APlanThatDidNotTakeACall_IsSaidInTheLog(HttpStatusCode status, string code, LogLevel level)
    {
        _wire.OpenAi = _ => Refused(status, code);

        await SayAsync(Client());

        var line = _log.Entries.ShouldHaveSingleItem();
        line.Level.ShouldBe(level);
        line.Message.ShouldContain($"{code}, param tools[0]: no");
        line.Message.ShouldContain(Household);
    }

    // A recording the model read, as it is sent: in a message after the tool's answer.
    [Fact]
    public async Task ARecordingToHear_IsAskedOfOpenRouter()
    {
        var recording = ReadClips.Clip([1, 2], "audio/mpeg", "/note.m4a", 10);
        await Client().GetStreamingResponseAsync(
        [
            new(ChatRole.User, "what is said?"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_1", "read", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", new List<AIContent> { new TextContent("note"), recording })])
        ]).ToListAsync();

        _wire.Hosts.ShouldBe(["openrouter.test"]);
        _wire.Sent[0].Body.ToJsonString().ShouldContain("input_audio");
    }

    // A recording read while OpenRouter answered is still in view when the plan answers again. The plan takes
    // no sound, and the whole conversation is cached with it: asking OpenRouter for the sound's sake would
    // read all of it anew.
    [Fact]
    public async Task AConversationHoldingARecording_IsStillThePlansToAnswer_WithTheRecordingNotPlayed()
    {
        await AfterARecordingAsync(Client(readImages: new OneRecording()));

        _wire.Hosts.ShouldBe(["openai.test"]);
        var sent = _wire.Sent[0].Body.ToJsonString();
        sent.ShouldNotContain("input_audio");
        sent.ShouldContain("was not played");
    }

    [Fact]
    public async Task ARecording_IsPlayedWhereOpenRouterAnswers_ThoughThereIsAPlan()
    {
        _sessions.Pause("connection-1", "wait");

        await AfterARecordingAsync(Client(readImages: new OneRecording()));

        _wire.Hosts.ShouldBe(["openrouter.test"]);
        _wire.Sent[0].Body.ToJsonString().ShouldContain("input_audio");
    }

    private static Task AfterARecordingAsync(IChatClient client) => client.GetStreamingResponseAsync(
        [
            new(ChatRole.User, "what is said?"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_1", "read", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", FsResultContract.ToNode(new FsAudioReadResult
            {
                FilePath = "/note.m4a", MediaType = "audio/mp4", DurationSeconds = 10, FromSeconds = 0, ToSeconds = 10, Shown = true, ClipBytes = 2
            }))])
        ],
        new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ConversationContextMeta.OptionsKey] = new ConversationContext("jonas", "7:1", "fran", new ReplyTarget("signalr", "topic"))
            }
        }).ToListAsync().AsTask();

    private sealed class OneRecording : IReadImageStore
    {
        public Task PutAsync(string conversationId, string callId, ReadImage image, CancellationToken ct) => Task.CompletedTask;

        public Task<ReadImage?> GetAsync(string conversationId, string callId, CancellationToken ct) =>
            Task.FromResult<ReadImage?>(new ReadImage { VirtualPath = "/note.m4a", MediaType = "audio/mpeg", Bytes = [1, 2] });

        public Task DeleteAsync(string conversationId, string callId, CancellationToken ct) => Task.CompletedTask;
    }

    private IReadOnlyList<string> SealsSent() =>
    [
        .. _wire.Sent[^1].Body["input"]!.AsArray().Select(i => i!["encrypted_content"]?.GetValue<string>()).OfType<string>()
    ];

    private static async Task<List<ChatMessage>> CalledAsync(IChatClient client)
    {
        List<ChatMessage> messages = [new(ChatRole.User, "take a look")];
        messages.AddRange((await client.GetStreamingResponseAsync(messages).ToListAsync()).ToChatResponse().Messages);
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("call_1", "looked")]));
        return messages;
    }

    private static readonly string _summary = "SUMMARY: one render done. " + new string('s', 400);

    private OpenRouterChatClient Summarising(bool key = true, bool allowsOpenRouter = true, TimeProvider? clock = null) =>
        Client(key: key, allowsOpenRouter: allowsOpenRouter, clock: clock, summaries: new ConversationSummaries(_kept, new AgentKey("7:1", "jonas").ToString(), _ => null));

    private static ChatMessage[] ASummaryAsk()
    {
        var ask = new ChatMessage(ChatRole.User, "/compact");
        ask.MarkCompaction();
        ask.SetEntryId("ask-1");
        return [new(ChatRole.User, new string('x', 8_000)), new(ChatRole.Assistant, "Done."), ask];
    }

    private OpenRouterChatClient Client(
        string model = Luna, bool key = true, string? sessionId = null, IReadOnlyList<string>? efforts = null,
        string connection = "connection-1", IReadOnlyList<string>? ownEfforts = null, ConversationSummaries? summaries = null,
        IReadImageStore? readImages = null, bool allowsOpenRouter = true, TimeProvider? clock = null, TimeSpan? answerWithin = null) =>
        new("https://openrouter.test/api/v1", key ? "or-key" : "", model, sessionId: sessionId, transportHandler: _wire,
            modelOwnEfforts: _ => ownEfforts ?? [],
            summaries: summaries,
            readImageStore: readImages,
            timeProvider: clock,
            answerWithin: answerWithin,
            chatGptPlan: new ChatGptPlanPayment(
                Household,
                new ChatGptPlan(connection, [new("gpt-6-luna", Efforts: efforts), new("gpt-6.3-astra", Efforts: efforts)])
                {
                    AllowsOpenRouter = allowsOpenRouter
                },
                _sessions, OpenRouterPays: key));

    private static Task<string> SayAsync(IChatClient client, string words = "hi") =>
        SayAsync(client, [new ChatMessage(ChatRole.User, words)]);

    private static async Task<string> SayAsync(IChatClient client, ChatMessage[] messages) =>
        string.Concat((await client.GetStreamingResponseAsync(messages).ToListAsync()).Select(u => u.Text));

    private const string Opened =
        "data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"in_progress\"}}\n\n";

    private static string Delta(string text) =>
        "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"message\",\"id\":\"msg_1\",\"role\":\"assistant\",\"status\":\"in_progress\",\"content\":[]}}\n\n"
        + $"data: {{\"type\":\"response.output_text.delta\",\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":\"{text}\"}}\n\n";

    private static string Completed(string output = "[]") =>
        "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1788300608,\"status\":\"completed\",\"model\":\"gpt-6-luna\",\"output\":"
        + output + ",\"usage\":{\"input_tokens\":3,\"output_tokens\":2,\"total_tokens\":5}}}\n\n";

    private static string FailedEvent(string code, string message = "no") =>
        "data: {\"type\":\"response.failed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1788300608,\"status\":\"failed\",\"model\":\"gpt-6-luna\",\"output\":[],\"error\":{\"code\":\""
        + code + "\",\"message\":\"" + message + "\"}}}\n\n";

    private static string ErrorEvent(string code, string message = "no") =>
        $"data: {{\"type\":\"error\",\"code\":\"{code}\",\"message\":\"{message}\",\"param\":null,\"sequence_number\":3}}\n\n";

    private static string ReasonedCall(string seal)
    {
        var reasoning = $"{{\"type\":\"reasoning\",\"id\":\"rs_1\",\"summary\":[],\"encrypted_content\":\"{seal}\"}}";
        const string call =
            "{\"type\":\"function_call\",\"id\":\"fc_1\",\"call_id\":\"call_1\",\"name\":\"look\",\"arguments\":\"{}\",\"status\":\"completed\"}";
        return Opened
               + "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"type\":\"reasoning\",\"id\":\"rs_1\",\"summary\":[]}}\n\n"
               + $"data: {{\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{reasoning}}}\n\n"
               + "data: {\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"type\":\"function_call\",\"id\":\"fc_1\",\"call_id\":\"call_1\",\"name\":\"look\",\"arguments\":\"\",\"status\":\"in_progress\"}}\n\n"
               + $"data: {{\"type\":\"response.output_item.done\",\"output_index\":1,\"item\":{call}}}\n\n"
               + Completed($"[{reasoning},{call}]");
    }

    private static HttpResponseMessage Ok() => Sse(Opened + Delta("ok") + Completed());

    private static HttpResponseMessage Failed(string code) => Sse(Opened + FailedEvent(code));

    private static HttpResponseMessage Overloaded(string toldAs) => toldAs switch
    {
        "an error event" => Sse(Opened + ErrorEvent("server_is_overloaded")),
        "a failed response" => Failed("server_is_overloaded"),
        _ => Refused(HttpStatusCode.ServiceUnavailable, "server_is_overloaded")
    };

    private static HttpResponseMessage Sse(string events) =>
        new(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };

    private static HttpResponseMessage Silent() =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SilentAfter(Encoding.UTF8.GetBytes(Opened))) { Headers = { { "Content-Type", "text/event-stream" } } }
        };

    private static HttpResponseMessage Refused(HttpStatusCode status, string? code) =>
        new(status)
        {
            Content = new StringContent(
                code is null ? "{\"detail\":\"no\"}" : $"{{\"error\":{{\"code\":\"{code}\",\"param\":\"tools[0]\",\"message\":\"no\"}}}}", Encoding.UTF8, "application/json")
        };

    private sealed record Request(string Address, string Authorization, string? Encoding, string? Session, JsonObject Body);

    // Both providers at the transport, told apart by the host asked.
    private sealed class Wire : HttpMessageHandler
    {
        public List<Request> Sent { get; } = [];
        public IReadOnlyList<string> Hosts => [.. Sent.Select(s => new Uri(s.Address).Host)];
        public Func<Request, HttpResponseMessage> OpenAi { get; set; } = _ => Ok();
        public Func<Request, HttpResponseMessage> OpenRouter { get; set; } = _ => Ok();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var encoding = request.Content!.Headers.ContentEncoding.SingleOrDefault();
            await using var raw = await request.Content.ReadAsStreamAsync(cancellationToken);
            await using var body = encoding == "zstd" ? new ZstandardStream(raw, CompressionMode.Decompress) : raw;
            var sent = new Request(request.RequestUri!.ToString(), request.Headers.Authorization!.ToString(), encoding,
                request.Headers.TryGetValues("session-id", out var session) ? session.Single() : null,
                (await JsonNode.ParseAsync(body, cancellationToken: cancellationToken))!.AsObject());
            Sent.Add(sent);
            return request.RequestUri.Host == "openai.test" ? OpenAi(sent) : OpenRouter(sent);
        }
    }

    private sealed class SilentAfter(byte[] said) : MemoryStream(said)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return read;
        }
    }

    private sealed class Kept : IConversationCompactions
    {
        public ConversationCompaction? Compaction { get; private set; }

        public Task<ConversationCompaction?> FindAsync(string history, CancellationToken ct) => Task.FromResult(Compaction);

        public Task KeepAsync(string history, ConversationCompaction compaction, CancellationToken ct)
        {
            Compaction = compaction;
            return Task.CompletedTask;
        }
    }

    // The accounts service, lending a new token each time it is asked.
    private sealed class Tokens : IChatGptPlanTokens
    {
        private readonly ConcurrentQueue<string?> _asked = new();

        public IReadOnlyList<string?> Asked => [.. _asked];
        public string Connection { get; set; } = "connection-1";
        public Func<int, ChatGptPlanToken?>? Answer { get; set; }

        public Task<ChatGptPlanToken?> ChatGptPlanTokenAsync(string householdId, string? refused, CancellationToken ct)
        {
            householdId.ShouldBe(Household);
            _asked.Enqueue(refused);
            return Task.FromResult(Answer is null ? new ChatGptPlanToken(Connection, $"token-{_asked.Count}", 3600) : Answer(_asked.Count));
        }
    }
}
using System.Text.Json.Nodes;
using Domain.DTOs;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;
using static Tests.Unit.Infrastructure.Agents.ChatClients.ScriptedResponses;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A provider says in the stream, under a 200, that it could not answer ("Our servers are currently
// overloaded"). Where the turn goes on all the same it is a temporary error, said on the call it came after;
// where nothing goes on, it is the turn's failure, as one said before the answer began is.
public class OpenRouterChatClientFailedAnswerTests
{
    private const string Overloaded = "Our servers are currently overloaded. Please try again later.";

    private static readonly ChatMessage[] _asked = [new(ChatRole.User, "look into it")];

    private static readonly ChatMessage[] _afterTwoResults =
    [
        .. _asked,
        new(ChatRole.Assistant, [new FunctionCallContent("call-1", "look"), new FunctionCallContent("call-2", "look")]),
        new(ChatRole.Tool, [new FunctionResultContent("call-2", "found")]),
        new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")])
    ];

    public static TheoryData<string> Failures => [Failed("server_is_overloaded", Overloaded), FailedResponse("server_is_overloaded", Overloaded)];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailureAfterAToolResult_IsAskedAgain_AndSaidOnTheLastCallOfTheRound(string failure)
    {
        var wire = new ScriptedResponses(Whole(failure), Whole(Word("Done."), Completed()));

        var updates = await AskAsync(wire, _afterTwoResults);

        wire.Asked.Count.ShouldBe(2);
        updates.ToChatResponse().Text.ShouldBe("Done.");
        Errors(updates).ShouldBe([("call-2", Overloaded)]);
    }

    // A thought it had begun goes with the answer, as one the line took does.
    [Fact]
    public async Task AFailureAfterAThought_IsAskedAgain_AndTheThoughtIsNoPartOfTheNextRequest()
    {
        var wire = new ScriptedResponses(
            Whole(Call("call_1", "look"), Completed()),
            Whole(Thinking("rs_A", "Half a thought"), Failed("server_is_overloaded", Overloaded)),
            Whole(Thought("rs_B", "seal-B"), Call("call_2", "look"), Completed()),
            Whole(Word("Done."), Completed()));

        var updates = await AskAsync(wire, _asked);

        Errors(updates).ShouldBe([("call_1", Overloaded)]);
        // What is sent on is the conversation alone: neither the lost thought nor the error.
        wire.Asked[3]["input"]!.AsArray().Select(i => i!["type"]!.GetValue<string>()).ShouldBe(
            ["message", "function_call", "function_call_output", "reasoning", "function_call", "function_call_output"]);
        wire.Asked[3].ToJsonString().ShouldNotContain("overloaded");
        wire.Asked[3].ToJsonString().ShouldNotContain("Half a thought");
    }

    // A call comes whole or not at all: it is made, and the turn goes on from its result.
    [Fact]
    public async Task AFailureAfterACall_LeavesTheCallMade_AndIsSaidOnIt()
    {
        var wire = new ScriptedResponses(
            Whole(Word("Looking."), Call("call_1", "look"), Failed("server_is_overloaded", Overloaded)),
            Whole(Word("Done."), Completed()));

        var updates = await AskAsync(wire, _asked);

        wire.Asked.Count.ShouldBe(2);
        string.Concat(updates.Select(u => u.Text)).ShouldBe("Looking.Done.");
        Errors(updates).ShouldBe([("call_1", Overloaded)]);
    }

    // An overload lasts for minutes, so it is waited out ten times (user's decision, 2026-12-24), each wait longer
    // than the last and none so long that the person is better off asking again.
    [Theory]
    [InlineData("server_is_overloaded")]
    [InlineData("slow_down")]
    public async Task AnOverload_IsWaitedOutTenTimes_AndThenIsTheTurnsFailure(string code)
    {
        var clock = new WaitlessClock();
        var wire = new ScriptedResponses([.. Enumerable.Range(0, 12).Select(_ => Whole(Failed(code, Overloaded)))]);
        List<ChatResponseUpdate> shown = [];

        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(wire, _afterTwoResults, clock, shown: shown))).Message.ShouldBe(Overloaded);

        wire.Asked.Count.ShouldBe(11);
        clock.Waits.Select(w => w.TotalSeconds).ShouldBe([3, 6, 9, 12, 15, 18, 21, 24, 27, 30]);
        // The same news once, however often it is met.
        Errors(shown).ShouldBe([("call-2", Overloaded)]);
    }

    // There is no call to say it on, and what comes of it is the whole answer.
    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AnOverloadAfterThePersonsOwnMessage_IsWaitedOut_WithNothingShownOfIt(string failure)
    {
        var wire = new ScriptedResponses(
            Whole(failure), Whole(Thinking("rs_A", "Half a thought"), failure), Whole(Word("Done."), Completed()));

        var updates = await AskAsync(wire, _asked);

        wire.Asked.Count.ShouldBe(3);
        updates.ToChatResponse().Text.ShouldBe("Done.");
        updates.SelectMany(u => u.Contents).OfType<ErrorContent>().ShouldBeEmpty();
    }

    // Words the person was reading are carried on, as those a lost line cut short are.
    [Fact]
    public async Task AnOverloadAfterWords_IsWaitedOut_AndTheRestIsTheSameReply()
    {
        var wire = new ScriptedResponses(
            Whole(Word("Once upon"), FailedResponse("server_is_overloaded", Overloaded)), Whole(Word(" a time."), Completed()));

        var reply = (await AskAsync(wire, _afterTwoResults)).ToChatResponse().Messages.ShouldHaveSingleItem();

        reply.Text.ShouldBe("Once upon a time.");
        reply.Contents.OfType<ErrorContent>().ShouldBeEmpty();
        wire.Asked[1]["input"]!.AsArray()[^1]!.ToJsonString().ShouldContain("Continue your previous reply");
    }

    // Half a document and the rest of it are only sometimes one.
    [Fact]
    public async Task AnOverloadHalfwayThroughADocument_IsTheFailureItWas()
    {
        var wire = new ScriptedResponses(Whole(Word("{"), Failed("server_is_overloaded", Overloaded)));

        await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(wire, _asked, format: ChatResponseFormat.Json));

        wire.Asked.Count.ShouldBe(1);
    }

    // The provider's own error, which is over sooner or not at all: as often as any request is asked again.
    [Fact]
    public async Task AServerError_IsAskedAgainAsALostLineIs()
    {
        var clock = new WaitlessClock();
        var wire = new ScriptedResponses([.. Enumerable.Range(0, 6).Select(_ => Whole(Failed("server_error", "It broke.")))]);

        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(wire, _asked, clock))).Message.ShouldBe("It broke.");

        wire.Asked.Count.ShouldBe(4);
        clock.Waits.Select(w => w.TotalSeconds).ShouldBe([2, 4]);
    }

    [Fact]
    public async Task AHostThatIsAskedNothingTwice_IsNotAskedAgainForAnOverload()
    {
        var wire = new ScriptedResponses(Whole(Failed("server_is_overloaded", Overloaded)));

        await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(wire, _afterTwoResults, maxRetries: 0));

        wire.Asked.Count.ShouldBe(1);
    }

    // Any other failure waiting does not mend: asked about once more after a tool's result, and otherwise never.
    [Fact]
    public async Task AFailureNothingGoesOnFrom_IsTheTurnsFailure()
    {
        var beforeAWord = new ScriptedResponses(Whole(Failed("invalid_prompt", "No.")));
        var afterWords = new ScriptedResponses(Whole(Word("Once upon"), FailedResponse("invalid_prompt", "No.")));
        var toldTwice = new ScriptedResponses(Whole(Failed("invalid_prompt", "No.")), Whole(Failed("invalid_prompt", "No.")));

        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(beforeAWord, _asked))).Message.ShouldBe("No.");
        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(afterWords, _afterTwoResults))).Message.ShouldBe("No.");
        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(toldTwice, _afterTwoResults))).Message.ShouldBe("No.");

        beforeAWord.Asked.Count.ShouldBe(1);
        afterWords.Asked.Count.ShouldBe(1);
        toldTwice.Asked.Count.ShouldBe(2);
    }

    // A failure that gives no reason is still told as one: with no words, a page drew nothing at all.
    [Fact]
    public async Task AFailureWithNoReason_IsStillToldAsOne()
    {
        var wire = new ScriptedResponses(Whole("""{"type":"error","sequence_number":1,"code":null,"message":"","param":null}"""));

        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(wire, _asked))).Message.ShouldBe("the provider failed to answer");
    }

    // An error a kept conversation holds is its reader's, never the model's.
    [Fact]
    public async Task AnErrorTheConversationHolds_IsNotSent()
    {
        var plain = new ScriptedResponses(Whole(Word("Done."), Completed()));
        var holding = new ScriptedResponses(Whole(Word("Done."), Completed()));

        await AskAsync(plain, [.. _afterTwoResults, new(ChatRole.Assistant, "Found."), new(ChatRole.User, "go on")]);
        await AskAsync(holding,
        [
            .. _afterTwoResults[..^1],
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "found"), TemporaryError.After("call-2", new ErrorContent(Overloaded))]),
            new(ChatRole.Assistant, [TemporaryError.After("call-2", new ErrorContent(Overloaded)), new TextContent("Found.")]),
            new(ChatRole.User, "go on")
        ]);

        JsonNode.DeepEquals(plain.Asked[0]["input"], holding.Asked[0]["input"]).ShouldBeTrue(holding.Asked[0].ToJsonString());
    }

    private static IReadOnlyList<(string? Call, string Message)> Errors(IEnumerable<ChatResponseUpdate> updates) =>
        [.. updates.SelectMany(u => u.Contents).OfType<ErrorContent>().Select(e => (TemporaryError.CallOf(e), e.Message))];

    private static async Task<List<ChatResponseUpdate>> AskAsync(
        ScriptedResponses wire, IEnumerable<ChatMessage> messages, WaitlessClock? clock = null, int? maxRetries = null,
        ChatResponseFormat? format = null, List<ChatResponseUpdate>? shown = null)
    {
        using var client = new OpenRouterChatClient(
                "http://openrouter.test/api/v1", "or-key", "openai/gpt-6.3-astra", transportHandler: wire,
                timeProvider: clock ?? new WaitlessClock(), maxRetries: maxRetries)
            .AsBuilder().UseFunctionInvocation().Build();
        shown ??= [];
        await foreach (var update in client.GetStreamingResponseAsync(
                           messages, new ChatOptions { ResponseFormat = format, Tools = [AIFunctionFactory.Create(() => "found", "look")] }))
        {
            shown.Add(update);
        }

        return shown;
    }
}
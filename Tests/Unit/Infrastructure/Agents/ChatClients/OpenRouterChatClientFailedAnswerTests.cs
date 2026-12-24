using System.Text.Json.Nodes;
using Domain.DTOs;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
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

    [Fact]
    public async Task AFailureToldTwice_IsTheTurnsFailure()
    {
        var wire = new ScriptedResponses(
            Whole(Failed("server_is_overloaded", Overloaded)), Whole(Failed("server_is_overloaded", Overloaded)));

        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(wire, _afterTwoResults))).Message.ShouldBe(Overloaded);

        wire.Asked.Count.ShouldBe(2);
    }

    // Nothing asks again for an answer the person was reading, nor for one to their own message.
    [Fact]
    public async Task AFailureNothingGoesOnFrom_IsTheTurnsFailure()
    {
        var beforeAWord = new ScriptedResponses(Whole(Failed("server_is_overloaded", Overloaded)));
        var afterWords = new ScriptedResponses(Whole(Word("Once upon"), FailedResponse("server_is_overloaded", Overloaded)));

        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(beforeAWord, _asked))).Message.ShouldBe(Overloaded);
        (await Should.ThrowAsync<AnswerFailedException>(() => AskAsync(afterWords, _afterTwoResults))).Message.ShouldBe(Overloaded);

        beforeAWord.Asked.Count.ShouldBe(1);
        afterWords.Asked.Count.ShouldBe(1);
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

    private static async Task<List<ChatResponseUpdate>> AskAsync(ScriptedResponses wire, IEnumerable<ChatMessage> messages)
    {
        using var client = new OpenRouterChatClient(
                "http://openrouter.test/api/v1", "or-key", "openai/gpt-6.3-astra", transportHandler: wire, timeProvider: new FakeTimeProvider())
            .AsBuilder().UseFunctionInvocation().Build();
        return await client
            .GetStreamingResponseAsync(messages, new ChatOptions { Tools = [AIFunctionFactory.Create(() => "found", "look")] })
            .ToListAsync();
    }
}
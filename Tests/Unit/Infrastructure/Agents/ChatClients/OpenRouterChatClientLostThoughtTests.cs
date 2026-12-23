using System.Text.Json.Nodes;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using static Tests.Unit.Infrastructure.Agents.ChatClients.ScriptedResponses;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A thought the line took with it was streamed already, so whoever puts the reply together holds it: joined to
// the next one it went back with the first one's id and the second one's seal, which OpenAI refuses on every
// request the conversation makes from there on. Asked over the wire and through the tool loop, since it is
// the request after the answer that carried it.
public class OpenRouterChatClientLostThoughtTests
{
    [Fact]
    public async Task AThoughtLostAfterAWord_IsNoPartOfTheNextRequest()
    {
        var wire = new ScriptedResponses(
            Lost(Word("Looking. "), Thinking("rs_A", "Half a thought")),
            Whole(Thinking("rs_B", "A whole thought"), Thought("rs_B", "seal-B"), Call("call_1", "look"), Completed()),
            Whole(Word("Done."), Completed()));

        var reply = await AskAsync(wire);

        Thoughts(wire.Asked[1]).ShouldBeEmpty();
        Thoughts(wire.Asked[2]).ShouldBe([("rs_B", "seal-B", "A whole thought")]);
        reply.ShouldContain("Looking.");
        reply.ShouldContain("Done.");
    }

    // It is then a message of its own: the model was asked again as if it had never begun.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AThoughtLostBeforeAnyWord_IsNoPartOfTheNextRequest(bool wasSealed)
    {
        var wire = new ScriptedResponses(
            Lost([Thinking("rs_A", "Half a thought"), .. wasSealed ? [Thought("rs_A", "seal-A")] : Array.Empty<string>()]),
            Whole(Thought("rs_B", "seal-B"), Call("call_1", "look"), Completed()),
            Whole(Word("Done."), Completed()));

        await AskAsync(wire);

        Thoughts(wire.Asked[2]).ShouldBe([("rs_B", "seal-B", "")]);
        wire.Asked[2]["input"]!.AsArray().Select(i => i!["type"]!.GetValue<string>())
            .ShouldBe(["message", "reasoning", "function_call", "function_call_output"]);
    }

    [Fact]
    public async Task ALineLostTwice_IsAskedForTheRest_WithTheThoughtsThatCameWhole()
    {
        var wire = new ScriptedResponses(
            Lost(Word("Once "), Thinking("rs_A", "Half a thought")),
            Lost(Thinking("rs_B", "A whole thought"), Thought("rs_B", "seal-B"), Word("upon "), Thinking("rs_C", "Another half")),
            Whole(Word("a time."), Completed()));

        var reply = await AskAsync(wire);

        reply.ShouldBe("Once upon a time.");
        Thoughts(wire.Asked[2]).ShouldBe([("rs_B", "seal-B", "A whole thought")]);
    }

    // A call that came whole is made, whatever the model had begun to think after it.
    [Fact]
    public async Task AThoughtLostAfterACall_IsNoPartOfTheNextRequest()
    {
        var wire = new ScriptedResponses(
            Lost(Thought("rs_A", "seal-A"), Call("call_1", "look"), Thinking("rs_B", "Half a thought")),
            Whole(Word("Done."), Completed()));

        await AskAsync(wire);

        wire.Asked.Count.ShouldBe(2);
        Thoughts(wire.Asked[1]).ShouldBe([("rs_A", "seal-A", "")]);
    }

    private static IReadOnlyList<(string? Id, string? Seal, string Said)> Thoughts(JsonObject asked) =>
    [
        .. asked["input"]!.AsArray().Where(i => i!["type"]?.GetValue<string>() == "reasoning").Select(i => (
            i!["id"]?.GetValue<string>(), i["encrypted_content"]?.GetValue<string>(),
            string.Concat(i["summary"]!.AsArray().Select(part => part!["text"]!.GetValue<string>()))))
    ];

    private static async Task<string> AskAsync(ScriptedResponses wire)
    {
        var clock = new FakeTimeProvider();
        using var client = new OpenRouterChatClient(
                "http://openrouter.test/api/v1", "or-key", "openai/gpt-6.3-astra", transportHandler: wire, timeProvider: clock)
            .AsBuilder().UseFunctionInvocation().Build();
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(() => "seen", "look")] };
        var answer = client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "look around")], options).ToListAsync().AsTask();
        // A later ask waits a little first.
        while (!answer.IsCompleted)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        return (await answer).ToChatResponse().Text;
    }
}
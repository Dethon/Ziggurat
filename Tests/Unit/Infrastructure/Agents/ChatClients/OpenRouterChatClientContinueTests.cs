using System.Text.Json.Nodes;
using Domain.Conversations;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A Continue as it reaches the wire: the conversation as it stood when it was cut off, for the model
// to pick up. Its hidden ask is sent only after the reply's own cut-off words, which no model can be
// handed to finish (Continuation.AsRead).
public class OpenRouterChatClientContinueTests
{
    private static OpenRouterChatClient Client(CapturingSseHandler handler) =>
        new("http://openrouter.test/api/v1", "or-key", "deepseek/deepseek-v4.1-flash", transportHandler: handler);

    private static List<string> Kinds(CapturingSseHandler handler) =>
        JsonNode.Parse(handler.CapturedBody!)!["input"]!.AsArray()
            .Select(i => i!["role"]?.GetValue<string>() ?? i["type"]!.GetValue<string>())
            .ToList();

    [Fact]
    public async Task AContinueAfterToolResults_SendsTheConversationAndNoAsk()
    {
        var handler = new CapturingSseHandler();
        var result = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "found")]);
        result.MarkInterrupted();

        await Client(handler).GetStreamingResponseAsync(
        [
            new ChatMessage(ChatRole.User, "look it up"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "lookup")]),
            result,
            Ask()
        ]).ToListAsync();

        Kinds(handler).ShouldBe(["user", "function_call", "function_call_output"], customMessage: handler.CapturedBody);
        handler.CapturedBody!.ShouldNotContain("Continue your previous reply");
    }

    [Fact]
    public async Task AContinueAfterCutOffWords_SendsTheAsk()
    {
        var handler = new CapturingSseHandler();
        var cut = new ChatMessage(ChatRole.Assistant, "Once upon");
        cut.MarkInterrupted();

        await Client(handler).GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "tell me"), cut, Ask()]).ToListAsync();

        Kinds(handler).ShouldBe(["user", "assistant", "user"], customMessage: handler.CapturedBody);
        handler.CapturedBody!.ShouldContain("Continue your previous reply");
    }

    private static ChatMessage Ask()
    {
        var ask = new ChatMessage(ChatRole.User, Continuation.Instruction);
        ask.MarkContinuation();
        return ask;
    }
}
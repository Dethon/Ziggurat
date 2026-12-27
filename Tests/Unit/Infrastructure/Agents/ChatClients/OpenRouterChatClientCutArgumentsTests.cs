using System.Text.Json;
using Domain.Conversations;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A model may cut a string of a call's arguments through an emoji. The adapter takes that JSON, and whatever
// writes the call down afterwards (the screen, the history, the next request) could not.
public class OpenRouterChatClientCutArgumentsTests
{
    private static async Task<FunctionCallContent> CalledWithAsync(string arguments)
    {
        var call = new FunctionCallContent("call-1", "domain__filesystem__create",
            JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments));
        var inner = new Mock<IChatClient>();
        inner
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns(new[] { new ChatResponseUpdate(ChatRole.Assistant, [call]) { FinishReason = ChatFinishReason.ToolCalls } }.ToAsyncEnumerable());
        var sut = new OpenRouterChatClient(inner.Object, "z-ai/glm-5.3");
        var response = await sut.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")]).ToChatResponseAsync();
        return response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task HalfOfACharacter_IsReplaced_SoTheCallCanBeWrittenDown()
    {
        var call = await CalledWithAsync("""{"content":"cut \ud83d","edits":[{"new":"\ude00","\ud83d":1}],"limit":3}""");

        call.Arguments!["content"].ShouldBeOfType<JsonElement>().GetString().ShouldBe("cut \uFFFD");
        call.Arguments["limit"].ShouldBeOfType<JsonElement>().GetInt32().ShouldBe(3);
        ToolSteps.Call(call).Arguments.ShouldNotBeNull().ShouldNotContain("ud83d");
    }
}
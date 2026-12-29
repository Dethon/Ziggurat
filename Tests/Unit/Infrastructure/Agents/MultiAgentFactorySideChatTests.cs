using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using Tests.Unit.Infrastructure.Agents.ChatClients;

namespace Tests.Unit.Infrastructure.Agents;

// A picture the main chat's model was shown is part of what a side chat's reads there, and rests under the main chat's
// conversation.
public sealed class MultiAgentFactorySideChatTests
{
    [Theory]
    [InlineData("main", true)]
    [InlineData(null, false)]
    public async Task APictureTheMainChatRead_IsShownToTheSideChatsModel(string? mainConversationId, bool shown)
    {
        var picture = TestPictures.Jpeg("plate");
        var kept = new Mock<IReadImageStore>();
        kept.Setup(s => s.GetAsync("main", "c1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReadImage { VirtualPath = "/plate.jpg", MediaType = "image/jpeg", Bytes = picture });
        var services = new Mock<IServiceProvider>();
        services.Setup(sp => sp.GetService(typeof(IReadImageStore))).Returns(kept.Object);
        var wire = new RecordingResponsesHandler();
        var factory = new MultiAgentFactory(
            services.Object, Mock.Of<IAgentDefinitionProvider>(),
            new OpenRouterConfig { ApiUrl = "http://openrouter.invalid/api/v1", ApiKey = "key" }, Mock.Of<IDomainToolRegistry>());

        using var client = factory.CreateChatClient("a/model", transportHandler: wire, mainConversationId: mainConversationId);
        await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.User, "look"),
                new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "domain__filesystem__file_read")]),
                new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", _read)]),
                new ChatMessage(ChatRole.User, "what is on the plate?")
            ],
            new ChatOptions
            {
                AdditionalProperties = new()
                {
                    [ConversationContextMeta.OptionsKey] = new ConversationContext("agent", "side", "fran", new ReplyTarget("signalr", "side"))
                }
            });

        wire.Bodies.ShouldHaveSingleItem().ToJsonString().Contains(Convert.ToBase64String(picture)[..40]).ShouldBe(shown);
    }

    private static readonly JsonNode _read = FsResultContract.ToNode(
        new FsImageReadResult { FilePath = "/plate.jpg", MediaType = "image/jpeg", SizeBytes = 4, Shown = true });
}
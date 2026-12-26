using System.Reflection;
using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.WebChat;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

public class QualifiedMcpToolTests(MetaEchoServerFixture fixture) : IClassFixture<MetaEchoServerFixture>
{
    private static readonly PropertyInfo _currentContextSetter =
        typeof(FunctionInvokingChatClient)
            .GetProperty("CurrentContext", BindingFlags.Public | BindingFlags.Static)!;

    private static readonly ChatOptions _inConversation = new()
    {
        AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [ConversationContextMeta.OptionsKey] = new ConversationContext("jack", "conv-1", "fran", new ReplyTarget("signalr", "conv-1"))
        }
    };

    private async Task<object?> CallAsync(string tool, ChatOptions? options, IReadImageStore? store = null)
    {
        await using var client = await McpClient.CreateAsync(McpTestSecret.Transport(fixture.McpEndpoint));
        var qualified = new QualifiedMcpTool("echo", (await client.ListToolsAsync()).Single(t => t.Name == tool), store);
        _currentContextSetter.SetValue(null, new FunctionInvocationContext
        {
            Options = options,
            CallContent = new FunctionCallContent("call-1", qualified.Name)
        });
        try
        {
            return await qualified.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);
        }
        finally
        {
            _currentContextSetter.SetValue(null, null);
        }
    }

    [Fact]
    public async Task ACallInAConversation_CarriesItsContextAsMeta()
    {
        var result = await CallAsync("echo_meta", _inConversation);

        var text = result is string s ? s : JsonSerializer.Serialize(result);
        text.ShouldContain(ChannelProtocol.ConversationContextMetaKey);
        text.ShouldContain("conv-1");
        text.ShouldContain("signalr");
    }

    // The client hands over a lone block as itself, in no list: left so, its bytes went into the history.
    [Fact]
    public async Task APictureAServerAnswersWith_RestsInTheStore_UnderTheKeyItsAnswerIsReadBy()
    {
        var kept = new List<(string Conversation, string Key, ReadImage Picture)>();
        var store = new Mock<IReadImageStore>();
        store.Setup(s => s.PutAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ReadImage>(), It.IsAny<CancellationToken>()))
            .Callback((string conversation, string key, ReadImage picture, CancellationToken _) => kept.Add((conversation, key, picture)))
            .Returns(Task.CompletedTask);

        var result = await CallAsync("picture", _inConversation, store.Object);

        var (conversation, key, picture) = kept.ShouldHaveSingleItem();
        conversation.ShouldBe("conv-1");
        picture.Bytes.ShouldBe(MetaEchoTool.Picture);
        ToolResult.Of(new FunctionResultContent("call-1", result)).Shown.ShouldHaveSingleItem().Key.ShouldBe(key);
        JsonSerializer.Serialize(result).ShouldNotContain(Convert.ToBase64String(MetaEchoTool.Picture));
    }

    // The client hands a refusal over as the protocol's own result, in JSON, where any other answer is its words.
    [Fact]
    public async Task ARefusal_IsDrawnAsAFailedCall_InTheServersWords()
    {
        var step = ToolSteps.Result(new FunctionResultContent("call-1", await CallAsync("refuse", _inConversation)));

        (step.Outcome, step.Result).ShouldBe((ToolCallOutcome.Failed, "no \"such\" page"));
    }

    // Nothing to key the bytes under: stored, they would rest where no send looks.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task APictureWithNowhereToRest_StaysInTheAnswer(bool stores, bool converses)
    {
        var store = new Mock<IReadImageStore>(MockBehavior.Strict);

        var result = await CallAsync("picture", converses ? _inConversation : null, stores ? store.Object : null);

        result.ShouldBeOfType<DataContent>().Data.ToArray().ShouldBe(MetaEchoTool.Picture);
    }
}
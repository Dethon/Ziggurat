using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using StackExchange.Redis;
using Tests.Unit.Infrastructure;

namespace Tests.Integration.StateManagers;

// What a turn was sent of a tool's answer is what every later turn is sent of it, or the provider's cached
// prompt ends there and a ChatGPT plan's conversation is uploaded whole.
public partial class RedisThreadStateStoreTests
{
    private const string Page = "Page text with \"quotes\" and año\n\n{\"status\":\"success\",\"url\":\"https://x.test\"}";

    // Each shape an answer has while its turn runs, by who gives it.
    private static async Task<object?> LiveAsync(string shape) => shape switch
    {
        "a server's several blocks" => Page,
        "a server's one block" => new TextContent("""{"ok":true,"name":"salón"}"""),
        "one block in a list" => new List<AIContent> { new TextContent("""{"ok":true}""") },
        "words beside a picture" => new AIContent[] { new TextContent("a chart"), new DataContent(new byte[] { 1, 2, 3 }, "image/png") },
        "a server's refusal" => JsonSerializer.SerializeToElement(new { content = new[] { new { type = "text", text = "no \"such\" page" } }, isError = true }),
        "a string of the agent's own tool" => await AIFunctionFactory.Create(() => "a \"b\"\nñ", "t").InvokeAsync(new()),
        "JSON of the agent's own tool" => await AIFunctionFactory.Create(() => new JsonObject { ["ok"] = true, ["text"] = "año \"x\" <b>", ["n"] = 1.0 }, "t").InvokeAsync(new()),
        "nothing of the agent's own tool" => await AIFunctionFactory.Create(JsonNode? () => null, "t").InvokeAsync(new()),
        "JSON that names a type as a kept part does" => JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["$type"] = "text", ["Text"] = "x" }),
        "a picture read off a mount" => await AIFunctionFactory.Create(() => FsResultContract.ToNode(
            new FsImageReadResult { FilePath = "/vault/año.png", MediaType = "image/png", SizeBytes = 3, Shown = true }), "t").InvokeAsync(new()),
        "a page's pictures" => string.Join("\n\n", new[] { """{"status":"success","imageCount":2}""" }.Concat(new[] { "Un año", "Another" }
            .Select(label => FsResultContract.ToNode(new PageImageResult
            {
                ImageRef = "i-1", Label = label, MediaType = "image/png", SizeBytes = 3, Shown = true
            }).ToJsonString()))),
        "a node" => new JsonObject { ["ok"] = false, ["message"] = "año" },
        "no answer" => null,
        "a declined call" => ApprovalRejection.ResultFor("mcp__websearch__web_browse"),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
    };

    [Theory]
    [InlineData("a server's several blocks")]
    [InlineData("a server's one block")]
    [InlineData("one block in a list")]
    [InlineData("words beside a picture")]
    [InlineData("a server's refusal")]
    [InlineData("a string of the agent's own tool")]
    [InlineData("JSON of the agent's own tool")]
    [InlineData("nothing of the agent's own tool")]
    [InlineData("JSON that names a type as a kept part does")]
    [InlineData("a node")]
    [InlineData("a picture read off a mount", 1)]
    [InlineData("a page's pictures", 2)]
    [InlineData("no answer")]
    [InlineData("a declined call")]
    public async Task AToolsAnswer_IsSentAndDrawnAsItWwordsHoweverOftenItIsKeptAndReadBack(string shape, int pictures = 0)
    {
        var store = NewStore();
        var key = $"thread-{Guid.NewGuid():N}";
        var live = Answered(await LiveAsync(shape));
        await store.AppendMessagesAsync(key, live);

        var kept = (await store.GetMessagesAsync(key))!;
        // As a fork or a rewrite keeps it: read, and written again.
        await store.SetMessagesAsync(key, kept);
        var again = (await store.GetMessagesAsync(key))!;

        var sent = await SentAsync(live);
        (await SentAsync(kept)).ShouldBe(sent);
        (await SentAsync(again)).ShouldBe(sent);
        _keysAsked.Distinct().Count().ShouldBe(pictures);
        Drawn(kept).ShouldBe(Drawn(live));
    }

    // A history from before answers were kept by their shape: every one of a server's, and the agent's own JSON,
    // is sent as it was; the words a tool of the agent's own returned are its words, no longer quoted.
    [Theory]
    [InlineData("a server's several blocks")]
    [InlineData("a server's one block")]
    [InlineData("one block in a list")]
    [InlineData("words beside a picture")]
    [InlineData("a server's refusal")]
    [InlineData("JSON of the agent's own tool")]
    [InlineData("a declined call")]
    [InlineData("a picture read off a mount")]
    [InlineData("a page's pictures")]
    [InlineData("a string of the agent's own tool", "a \"b\"\nñ")]
    public async Task AnAnswerAnEarlierBuildKept_IsSentAsItWas(string shape, string? words = null)
    {
        var key = $"thread-{Guid.NewGuid():N}";
        var live = Answered(await LiveAsync(shape));
        await redisFixture.Connection.GetDatabase().ListRightPushAsync(
            key, [.. live.Select(m => (RedisValue)JsonSerializer.Serialize(m))]);

        var kept = (await NewStore().GetMessagesAsync(key))!;

        (await SentAsync(kept)).ShouldBe(await SentAsync(words is null ? live : Answered(words)));
        Drawn(kept).ShouldBe(Drawn(live));
    }

    // Read back by every door the store has: what a turn finds at the end of the line, a rewrite's copy, and a
    // version put aside.
    [Fact]
    public async Task AToolsAnswer_ReadsBackAsItWwordsFromTheLinesEndAndFromAVersionPutAside()
    {
        var store = NewStore();
        var key = $"thread-{Guid.NewGuid():N}";
        var live = Answered(Page);
        live[0].SetEntryId("u1");
        live[2].SetEntryId("t1");
        await store.AppendMessagesAsync(key, live);

        ResultIn(await store.GetTailMessagesAsync(key, 1)).ShouldBe(Page);
        ResultIn(await store.GetMessagesFromAsync(key, 2)).ShouldBe(Page);
        ResultIn((await store.GetConversationAsync(key)).Messages).ShouldBe(Page);

        (await store.RewriteAsync(key, new PutAside("u1", "t1"))).ShouldBeOfType<Rewritten>();
        var aside = (await store.GetConversationAsync(key)).Versions.Values.ShouldHaveSingleItem().Inactive.ShouldHaveSingleItem();
        ResultIn(aside.Messages).ShouldBe(Page);
    }

    private static object? ResultIn(IReadOnlyList<ChatMessage>? messages) =>
        messages!.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ShouldHaveSingleItem().Result;

    private static ChatMessage[] Answered(object? result) =>
    [
        new(ChatRole.User, "look"),
        new(ChatRole.Assistant, [new FunctionCallContent("c1", "browse", new Dictionary<string, object?> { ["url"] = "https://x.test" })]),
        new(ChatRole.Tool, [new FunctionResultContent("c1", result)])
    ];

    private static ToolCallStep Drawn(ChatMessage[] messages) =>
        ToolSteps.Result(messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single());

    private readonly List<string> _keysAsked = [];

    // Asked in the conversation its pictures rest under, each the bytes of its own key.
    private async Task<string> SentAsync(ChatMessage[] messages)
    {
        var pictures = new Mock<IReadImageStore>();
        pictures.Setup(s => s.GetAsync("conv-1", Capture.In(_keysAsked), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string key, CancellationToken _) => new ReadImage { VirtualPath = key, MediaType = "image/png", Bytes = Encoding.UTF8.GetBytes(key) });
        var wire = new CapturingSseHandler();
        using var client = new OpenRouterChatClient(
            "http://openrouter.test/api/v1", "or-key", "vendor/model", transportHandler: wire, readImageStore: pictures.Object);
        var options = new ChatOptions
        {
            AdditionalProperties = new()
            {
                [ConversationContextMeta.OptionsKey] = new ConversationContext("jonas", "conv-1", "ana", new ReplyTarget("signalr", "conv-1"))
            }
        };
        await client.GetStreamingResponseAsync(messages, options).ToListAsync();
        return wire.CapturedBody!;
    }
}
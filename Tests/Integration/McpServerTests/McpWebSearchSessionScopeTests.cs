using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Tools.Web.Vfs;
using McpServerWebSearch.Modules;
using McpServerWebSearch.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;

namespace Tests.Integration.McpServerTests;

// Browser sessions used to be keyed on the MCP session id, which the 2026-07-28 protocol removed:
// RequireSessionId() then threw on every browse/snapshot/action call. The key is now the
// conversation carried in each call's _meta, so a conversation keeps its cookies and element refs
// across calls while a different conversation gets its own page.
public class McpWebSearchSessionScopeTests : IClassFixture<McpWebSearchSessionScopeTests.Host>
{
    private readonly RecordingBrowser _browser;
    private readonly string _endpoint;
    private readonly string _files;

    // One server for the class, each case reading what its own calls asked of the browser.
    public McpWebSearchSessionScopeTests(Host host)
    {
        (_browser, _endpoint, _files) = (host.Browser, host.Endpoint, host.Files);
        _browser.Forget();
    }

    public sealed class Host : IAsyncLifetime
    {
        private WebApplication _app = null!;
        private int _port;

        internal RecordingBrowser Browser { get; } = new();
        internal string Endpoint => $"http://localhost:{_port}/mcp";
        internal string Files { get; } = Path.Combine(Path.GetTempPath(), $"web-files-{Guid.NewGuid():N}");

        public async Task InitializeAsync() =>
            (_port, _app) = await TestPort.StartWebAsync(port =>
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
                builder.Services.ConfigureMcp(new McpSettings
                {
                    Camoufox = null,
                    CapSolver = null,
                    // The host starts the heartbeat, which dials the metrics connection: unreachable but
                    // well-formed, so it hands back a disconnected multiplexer instead of failing start-up.
                    RedisConnectionString = McpServerRegistrations.UnreachableRedis,
                    Mcp = McpTestSecret.Gate,
                    Files = new FilesConfiguration { Path = Files }
                });
                builder.Services.RemoveAll<IWebBrowser>();
                builder.Services.AddSingleton<IWebBrowser>(Browser);

                var built = builder.Build();
                built.MapMcp("/mcp");
                return built;
            });

        public async Task DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            TestPort.Release(_port);
            if (Directory.Exists(Files))
            {
                Directory.Delete(Files, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WebBrowse_KeysTheBrowserSessionOnTheConversation()
    {
        await using var client = await CreateClientAsync();
        var browse = (await client.ListToolsAsync()).Single(t => t.Name == "web_browse");

        await Browse(browse, "nabu", "conv-a");
        await Browse(browse, "nabu", "conv-a");
        await Browse(browse, "nabu", "conv-b");

        _browser.BrowseSessionIds.Count.ShouldBe(3);
        _browser.BrowseSessionIds.Distinct().Count().ShouldBe(2);
        _browser.BrowseSessionIds.ShouldContain("nabu:conv-a");
        _browser.BrowseSessionIds.ShouldContain("nabu:conv-b");
    }

    [Fact]
    public async Task WebSnapshotAndWebAction_ShareTheConversationsSession()
    {
        await using var client = await CreateClientAsync();
        var tools = await client.ListToolsAsync();

        await Browse(tools.Single(t => t.Name == "web_browse"), "nabu", "conv-c");
        await tools.Single(t => t.Name == "web_snapshot")
            .WithMeta(MetaFor("nabu", "conv-c"))
            .CallAsync(new Dictionary<string, object?>());
        await tools.Single(t => t.Name == "web_action")
            .WithMeta(MetaFor("nabu", "conv-c"))
            .CallAsync(new Dictionary<string, object?> { ["ref"] = "e-1" });

        _browser.BrowseSessionIds.ShouldHaveSingleItem().ShouldBe("nabu:conv-c");
        _browser.SnapshotSessionIds.ShouldHaveSingleItem().ShouldBe("nabu:conv-c");
        _browser.ActionSessionIds.ShouldHaveSingleItem().ShouldBe("nabu:conv-c");
    }

    // The browser knows a conversation by its session and the mount by its caller. Were the two to name
    // different directories, a download would land where no file tool looks and an upload find nothing.
    [Fact]
    public async Task AFileWrittenToTheMount_IsInTheFilesOfTheSessionTheBrowserActsOn()
    {
        await using var client = await CreateClientAsync();
        var tools = await client.ListToolsAsync();

        var written = await tools.Single(t => t.Name == "fs_blob_write")
            .WithMeta(MetaFor("nabu", "conv-files"))
            .CallAsync(new Dictionary<string, object?>
            {
                ["path"] = "cv.txt",
                ["contentBase64"] = Convert.ToBase64String("hello"u8)
            });
        written.IsError.ShouldNotBe(true, Text(written));
        await tools.Single(t => t.Name == "web_action")
            .WithMeta(MetaFor("nabu", "conv-files"))
            .CallAsync(new Dictionary<string, object?> { ["ref"] = "e-1", ["action"] = "upload", ["value"] = "/web/cv.txt" });

        var acted = _browser.Actions.ShouldHaveSingleItem();
        acted.Action.ShouldBe(WebActionType.Upload);
        var area = new WebFileAreas(_files, long.MaxValue).For(acted.SessionId);
        File.ReadAllText(area.Resolve(acted.Value!).ShouldNotBeNull()).ShouldBe("hello");

        // Another conversation's mount shows none of it.
        var listed = await tools.Single(t => t.Name == "fs_glob")
            .WithMeta(MetaFor("nabu", "conv-other"))
            .CallAsync(new Dictionary<string, object?> { ["basePath"] = "/", ["pattern"] = "*" });
        Text(listed).ShouldNotContain("cv.txt");
    }

    // The steps cross the wire as the model writes them: objects, with the verb by its name.
    [Fact]
    public async Task WebAction_TakesSeveralStepsInOneCall()
    {
        await using var client = await CreateClientAsync();
        var action = (await client.ListToolsAsync()).Single(t => t.Name == "web_action");

        var result = await action.WithMeta(MetaFor("nabu", "conv-steps")).CallAsync(new Dictionary<string, object?>
        {
            ["steps"] = new object[]
            {
                new Dictionary<string, object?> { ["ref"] = "e-1", ["action"] = "fill", ["value"] = "Ada" },
                new Dictionary<string, object?> { ["ref"] = "e-2" },
                new Dictionary<string, object?> { ["action"] = "press", ["value"] = "Enter" }
            }
        });

        result.IsError.ShouldNotBe(true);
        Text(result).ShouldContain("\"stepsDone\":3");
        _browser.Actions.Select(request => (request.Ref, request.Action, request.Value)).ShouldBe(
        [
            ("e-1", WebActionType.Fill, "Ada"), ("e-2", WebActionType.Click, null), (null, WebActionType.Press, "Enter")
        ]);
    }

    // The picture leaves as the protocol's image block behind its own envelope, on the
    // conversation's session: the bridge lifts it from there like any view_image picture.
    [Fact]
    public async Task WebScreenshot_AnswersWithAnImageBlockOnTheConversationsSession()
    {
        await using var client = await CreateClientAsync();
        var tools = await client.ListToolsAsync();

        var result = await tools.Single(t => t.Name == "web_screenshot")
            .WithMeta(MetaFor("nabu", "conv-d"))
            .CallAsync(new Dictionary<string, object?> { ["screen"] = 2 });

        _browser.ScreenshotRequests.ShouldHaveSingleItem().ShouldBe(new ScreenshotRequest("nabu:conv-d", 2));
        result.IsError.ShouldNotBe(true);
        result.Content.OfType<ImageContentBlock>().ShouldHaveSingleItem().MimeType.ShouldBe("image/jpeg");
        Text(result).ShouldContain("\"screen\":2");
    }

    [Theory]
    [InlineData("web_browse")]
    [InlineData("web_snapshot")]
    [InlineData("web_action")]
    [InlineData("web_screenshot")]
    public async Task BrowseTools_WithoutConversationContext_ReturnInvalidArgument(string toolName)
    {
        await using var client = await CreateClientAsync();

        var result = await client.CallToolAsync(
            toolName,
            new Dictionary<string, object?> { ["url"] = "https://example.com" });

        Text(result).ShouldContain("invalid_argument");
        Text(result).ShouldContain("Conversation context is missing");
        _browser.BrowseSessionIds.ShouldBeEmpty();
        _browser.SnapshotSessionIds.ShouldBeEmpty();
        _browser.ActionSessionIds.ShouldBeEmpty();
    }

    private Task<McpClient> CreateClientAsync() => McpClient.CreateAsync(
        McpTestSecret.Transport(_endpoint));

    private static async Task<CallToolResult> Browse(
        McpClientTool browse, string agentId, string conversationId)
        => await browse.WithMeta(MetaFor(agentId, conversationId)).CallAsync(
            new Dictionary<string, object?> { ["url"] = "https://example.com" });

    private static JsonObject MetaFor(string agentId, string conversationId)
    {
        var context = new ConversationContext(
            agentId, conversationId, "fran", new ReplyTarget("signalr", conversationId));
        return new JsonObject
        {
            [ChannelProtocol.ConversationContextMetaKey] =
                JsonSerializer.SerializeToNode(context, ChannelProtocol.SerializerOptions)
        };
    }

    private static string Text(CallToolResult result) => result.Content
        .OfType<TextContentBlock>()
        .Select(t => t.Text)
        .FirstOrDefault() ?? "";

    internal sealed class RecordingBrowser : IWebBrowser
    {
        public ConcurrentBag<string> BrowseSessionIds { get; } = [];
        public ConcurrentBag<string> SnapshotSessionIds { get; } = [];
        public ConcurrentBag<string> ActionSessionIds { get; } = [];
        public ConcurrentQueue<WebActionRequest> Actions { get; } = [];
        public ConcurrentBag<ScreenshotRequest> ScreenshotRequests { get; } = [];

        public void Forget()
        {
            BrowseSessionIds.Clear();
            SnapshotSessionIds.Clear();
            ActionSessionIds.Clear();
            Actions.Clear();
            ScreenshotRequests.Clear();
        }

        public Task<BrowseResult> NavigateAsync(BrowseRequest request, CancellationToken ct = default)
        {
            BrowseSessionIds.Add(request.SessionId);
            return Task.FromResult(new BrowseResult(
                request.SessionId, request.Url, BrowseStatus.Success,
                "Example", "content", 7, false, null, null, null, null));
        }

        public Task<BrowseResult> GetCurrentPageAsync(string sessionId, CancellationToken ct = default)
            => Task.FromResult(new BrowseResult(
                sessionId, "", BrowseStatus.SessionNotFound, null, null, 0, false, null, null, null, null));

        public Task<SnapshotResult> SnapshotAsync(SnapshotRequest request, CancellationToken ct = default)
        {
            SnapshotSessionIds.Add(request.SessionId);
            return Task.FromResult(new SnapshotResult(
                request.SessionId, "https://example.com", "- heading \"Example\"", 1, null));
        }

        public Task<WebActionResult> ActionAsync(WebActionRequest request, CancellationToken ct = default)
        {
            ActionSessionIds.Add(request.SessionId);
            Actions.Enqueue(request);
            return Task.FromResult(new WebActionResult(
                request.SessionId, WebActionStatus.Success, "https://example.com", false, null, null));
        }

        public Task<ImageFetchResult> FetchImagesAsync(
            ImageFetchRequest request, CancellationToken ct = default) =>
            Task.FromResult(new ImageFetchResult(request.SessionId, []));

        public Task<ScreenshotResult> ScreenshotAsync(ScreenshotRequest request, CancellationToken ct = default)
        {
            ScreenshotRequests.Add(request);
            return Task.FromResult(new ScreenshotResult(request.SessionId, ScreenshotStatus.Success,
                "https://example.com", "Example", "image/jpeg", [0xFF, 0xD8, 0xFF, 0xD9])
            {
                Screen = request.Screen ?? 1,
                Screens = 3
            });
        }

        public Task CloseSessionAsync(string sessionId, CancellationToken ct = default) => Task.CompletedTask;
    }
}
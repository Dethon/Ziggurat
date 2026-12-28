using System.Reflection;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Judgments;
using Domain.Security;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;
using Domain.Tools.Web.Vfs;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Infrastructure.Clients;
using Infrastructure.Clients.Browser;
using Infrastructure.Utils;
using Mcp.Hosting;
using McpServerWebSearch.Modules;
using McpServerWebSearch.Settings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A file of the vault given to a page in one call, over everything between them: the session a turn holds, the
// vault's server, the browse server with its own mount, and the browser.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public class BroughtUploadTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Site = "https://brought-uploads.test";

    private const string Page =
        """
        <!doctype html><html><body>
        <label>Your CV <input type="file" id="cv"></label>
        <button id="send">Send</button>
        <p id="said"></p>
        <script>
          document.getElementById('send').addEventListener('click', async () => {
            const file = document.getElementById('cv').files[0];
            document.getElementById('said').textContent = 'Sent ' + file.name + ': ' + await file.text();
          });
        </script>
        </body></html>
        """;

    private sealed record VaultSettings(string Name) : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AVaultsFile_IsGivenToThePageByItsOwnPath_AndNothingOfItStaysInTheBrowsersFiles()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var root = Directory.CreateTempSubdirectory("brought-uploads-").FullName;
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault", "me"));
        await File.WriteAllTextAsync(Path.Combine(vault.FullName, "cv.txt"), "ten years of pasta", cts.Token);
        var files = Path.Combine(root, "web");
        var areas = new WebFileAreas(files, 1024 * 1024);
        await using var browser = new PlaywrightWebBrowser(
            browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint!), files: areas,
            gestureDeadline: CamoufoxBackend.Patience);
        try
        {
            await using var webServer = await InMemoryMcpServer.StartAsync(services =>
            {
                services.ConfigureMcp(new McpSettings
                {
                    Camoufox = null,
                    CapSolver = null,
                    RedisConnectionString = McpServerRegistrations.UnreachableRedis,
                    Mcp = McpTestSecret.Gate,
                    Files = new FilesConfiguration { Path = files }
                });
                services.RemoveAll<IWebBrowser>();
                services.AddSingleton<IWebBrowser>(browser);
            });
            await using var vaultServer = await InMemoryMcpServer.StartAsync(services =>
            {
                services.AddSingleton(new TextDiskFileSystem(
                    "vault", "Notes.", new LocalFileSystemClient(),
                    new LibraryPathConfig(Path.Combine(root, "vault")), allowedExtensions: null, Arriving.Aside));
                services.AddToolServer(new VaultSettings("vault"))
                    .AddFileSystemTools<TextDiskFileSystem>()
                    .AddFileSystemResource<TextDiskFileSystem>();
            });
            await using var session = await ThreadSession.CreateAsync(
                [
                    McpServerEndpoint.Configured(vaultServer.Endpoint, McpTestSecret.Value),
                    McpServerEndpoint.Configured(webServer.Endpoint, McpTestSecret.Value)
                ],
                "jonas", "fran", "Test", [], FileSystemToolFeature.AllToolKeys, null, cts.Token,
                callTokens: McpTestSecret.CallTokens);

            var turn = new ConversationContext("jonas", $"conv-{Guid.NewGuid():N}", "fran", new ReplyTarget("signalr", "x"));
            var sessionId = $"{turn.AgentId}:{turn.ConversationId}";
            await browser.RouteOnContextAsync($"{Site}/**",
                route => route.FulfillAsync(new RouteFulfillOptions { ContentType = "text/html", Body = Page }));
            await browser.NavigateAsync(new BrowseRequest(sessionId, $"{Site}/") { Caller = JudgmentCaller.None }, cts.Token);
            var snapshot = (await browser.SnapshotAsync(new SnapshotRequest(sessionId), cts.Token)).Snapshot;
            var action = session.Tools.OfType<AIFunction>().Single(tool => tool.Name.EndsWith("__web_action", StringComparison.Ordinal));

            var given = await CallAsync(action, turn, cts.Token,
                ("ref", RefOf(snapshot, "Your CV")), ("action", "upload"), ("value", "/vault/me/cv.txt"));

            given.ShouldContain("\"status\":\"success\"");
            Directory.EnumerateFiles(areas.For(sessionId).Directory, "*", SearchOption.AllDirectories).ShouldBeEmpty();

            // The page has the file itself, not a path to a copy that is gone.
            var sent = await CallAsync(action, turn, cts.Token, ("ref", RefOf(snapshot, "Send")));
            sent.ShouldContain("Sent cv.txt: ten years of pasta");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The call as the tool loop makes it: the turn on the options the wire's _meta is read from, and on the call's
    // own arguments beside what may run unasked.
    private static async Task<string> CallAsync(
        AIFunction tool, ConversationContext turn, CancellationToken ct, params (string Name, object? Value)[] values)
    {
        var current = typeof(FunctionInvokingChatClient)
            .GetProperty(nameof(FunctionInvokingChatClient.CurrentContext), BindingFlags.Public | BindingFlags.Static)!;
        current.SetValue(null, new FunctionInvocationContext
        {
            Options = new ChatOptions
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [ConversationContextMeta.OptionsKey] = turn }
            }
        });
        try
        {
            var result = await tool.InvokeAsync(
                new AIFunctionArguments(values.ToDictionary(value => value.Name, value => value.Value))
                {
                    Context = new Dictionary<object, object?>
                    {
                        [ToolPermission.ContextKey] = new ToolPermission(_ => true),
                        [ConversationContext.ContextKey] = turn
                    }
                },
                ct);
            return JsonSerializer.Serialize(result).Replace("\\u0022", "\"").Replace("\\\"", "\"");
        }
        finally
        {
            current.SetValue(null, null);
        }
    }
}
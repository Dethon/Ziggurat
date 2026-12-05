using Domain.DTOs;
using Domain.Extensions;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Metrics;
using Infrastructure.StateManagers;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

public class McpAgentTests(McpLibraryServerFixture mcpFixture, RedisFixture redisFixture)
    : IClassFixture<McpLibraryServerFixture>, IClassFixture<RedisFixture>, IAsyncLifetime
{
    private FakeOpenRouter _model = null!;

    public async Task InitializeAsync() => _model = await FakeOpenRouter.StartAsync();

    public async Task DisposeAsync() => await _model.DisposeAsync();

    private OpenRouterChatClient CreateLlmClient() => FakeTurn.Client(_model);

    private McpAgent CreateAgent(OpenRouterChatClient llmClient)
    {
        var stateStore = new RedisThreadStateStore(redisFixture.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromMinutes(10) }, TimeProvider.System);
        return new McpAgent(
            TestAgentSpec.Default with { McpServerEndpoints = [McpServerEndpoint.Configured(mcpFixture.McpEndpoint, McpTestSecret.Value)] },
            llmClient,
            stateStore,
            NoOpMetricsPublisher.Instance,
            TimeProvider.System,
            [],
            [],
            // Signed as the deployment's agent signs, or every gated server refuses its calls.
            callTokens: McpTestSecret.CallTokens);
    }

    private async Task<List<AiResponse>> CallAsync(string tool, string arguments)
    {
        _model.Script(FakeOpenRouter.CallingToolNamed(tool, arguments));
        using var llmClient = CreateLlmClient();
        await using var agent = CreateAgent(llmClient);
        return await FakeTurn.RunAsync(agent, $"Use the {tool} tool.");
    }

    [Fact]
    public async Task Agent_WithMoveFileTool_CanMoveFileWithinLibrary()
    {
        // Move requires both paths to be under the library path.
        mcpFixture.CreateLibraryStructure("AgentMoveDestination");
        mcpFixture.CreateLibraryFile(Path.Combine("AgentMoveSource", "agent-test-file.mkv"), "fake content");
        var sourcePath = Path.Combine(mcpFixture.LibraryPath, "AgentMoveSource", "agent-test-file.mkv");
        var destPath = Path.Combine(mcpFixture.LibraryPath, "AgentMoveDestination", "agent-test-file.mkv");

        var responses = await CallAsync("fs_move",
            new System.Text.Json.Nodes.JsonObject { ["sourcePath"] = sourcePath, ["destinationPath"] = destPath }.ToJsonString());

        // Assert
        responses.ShouldNotBeEmpty();
        mcpFixture.FileExistsInLibrary(Path.Combine("AgentMoveDestination", "agent-test-file.mkv")).ShouldBeTrue();
        mcpFixture.FileExistsInLibrary(Path.Combine("AgentMoveSource", "agent-test-file.mkv")).ShouldBeFalse();
    }

    [Fact]
    public async Task Agent_WithFsDeleteTool_CanRemoveLeftoverDownloadDirectory()
    {
        // A leftover download directory whose torrent no longer exists.
        const int downloadId = 99999;
        var downloadSubDir = Path.Combine(mcpFixture.DownloadPath, downloadId.ToString());
        Directory.CreateDirectory(downloadSubDir);
        await File.WriteAllTextAsync(Path.Combine(downloadSubDir, "leftover.nfo"), "info file");

        var responses = await CallAsync("fs_delete", $$"""{"path":"downloads/{{downloadId}}"}""");

        // Assert
        responses.ShouldNotBeEmpty();
        Directory.Exists(downloadSubDir).ShouldBeFalse();
    }
}
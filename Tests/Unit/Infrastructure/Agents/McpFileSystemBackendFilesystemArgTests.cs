using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Infrastructure.Agents.Mcp;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents;

public class McpFileSystemBackendFilesystemArgTests
{
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> EmptyChunks()
    {
        await Task.CompletedTask;
        yield break;
    }

    // A server may serve several filesystems behind one set of tools, so every operation says which
    // one it is for, the byte streams included. Each refused, so no payload has to be shaped.
    private sealed class RefusedEverywhereBackend()
        : McpFileSystemBackend(null!, "watches", FileSystemOperations.ToolNames)
    {
        public List<(string Tool, Dictionary<string, object?> Args)> Calls { get; } = [];

        protected internal override Task<JsonNode> CallToolAsync(
            string toolName, Dictionary<string, object?> args, CancellationToken ct)
        {
            Calls.Add((toolName, args));
            return Task.FromResult<JsonNode>(ToolError.Create(ToolError.Codes.NotFound, "nothing here"));
        }
    }

    [Fact]
    public async Task EveryOperation_CarriesTheFilesystemName()
    {
        var backend = new RefusedEverywhereBackend();
        var ct = CancellationToken.None;

        await backend.ReadAsync("a", null, null, ct);
        await backend.CreateAsync("a", "c", false, true, ct);
        await backend.MakeDirectoryAsync("d/", ct);
        await backend.EditAsync("a", [new TextEdit("x", "y")], ct);
        await backend.GlobAsync("", "*", ct);
        await backend.SearchAsync("q", false, null, null, null, 5, 1, VfsTextSearchOutputMode.Content, ct);
        await backend.MoveAsync("a", "b", false, true, ct);
        await backend.MoveMatchingAsync("a", "b", new MoveSelection(["*"], null), true, CancellationToken.None);
        await backend.CopyAsync("a", "b", false, true, ct);
        await backend.DeleteAsync("a", ct);
        await backend.InfoAsync("a", ct);
        await backend.ExecAsync("a", "ls", null, ct);
        await backend.QueryAsync("a", "select 1", 5, ct);
        await backend.MoveOutCheckAsync("a", ct);
        await backend.PreviewAsync(new AskedCall(FileSystemOperations.Exec, "a") { Command = "./go" }, ct);
        await Should.ThrowAsync<FileSystemOperationException>(async () =>
        {
            await foreach (var _ in backend.ReadChunksAsync("a", ct))
            {
            }
        });
        await Should.ThrowAsync<FileSystemOperationException>(() =>
            backend.WriteChunksAsync("a", EmptyChunks(), true, true, ct));

        backend.Calls.Select(c => c.Tool).Distinct().ShouldBe(FileSystemOperations.ToolNames, ignoreOrder: true);
        backend.Calls.ShouldAllBe(c => Equals(c.Args["filesystem"], "watches"));
    }
}
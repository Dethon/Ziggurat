using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Security;
using Domain.Tools;
using Infrastructure.Utils;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace Tests.Integration.McpServers;

// A backend's refusal reaches the wire as its own envelope whichever fs_* tool it came through: an
// FsResult's error as it is, and a byte stream's, which has no envelope and throws its refusal
// (FileSystemOperationException), the same. A missing file read as bytes is `not_found` with the
// backend's hint, as read as text — never the retryable outage an exception's IOException base reads as.
public class FileSystemServerToolsTests
{
    private sealed record ProbeSettings(string Name) : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    private static Task<RunningServer> StartAsync() => InMemoryMcpServer.StartAsync(services =>
    {
        services.AddSingleton<RefusingFileSystem>();
        services.AddToolServer(new ProbeSettings("probe")).AddFileSystemTools<RefusingFileSystem>();
    });

    private static async Task<(bool? IsError, JsonNode Body)> CallAsync(
        RunningServer server, string tool, params (string Name, object? Value)[] args)
    {
        var result = await server.Client.CallToolAsync(new CallToolRequestParams
        {
            Name = tool,
            Arguments = args.ToDictionary(a => a.Name, a => JsonSerializer.SerializeToElement(a.Value))
        });
        return (result.IsError, JsonNode.Parse(InMemoryMcpServer.Text(result))!);
    }

    [Theory]
    [InlineData("fs_read")]
    [InlineData("fs_blob_read")]
    public async Task AMissingFile_IsNotFoundWithTheBackendsHint_WhicheverToolReadsIt(string tool)
    {
        await using var server = await StartAsync();

        var (isError, body) = await CallAsync(server, tool, ("path", "nope/watch.json"));

        isError.ShouldBe(true);
        body["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound, body.ToJsonString());
        body["message"]!.GetValue<string>().ShouldBe("Path not found: nope/watch.json");
        body["retryable"]!.GetValue<bool>().ShouldBeFalse();
        body["hint"]!.GetValue<string>().ShouldBe(RefusingFileSystem.Hint);
    }

    [Fact]
    public async Task AStreamedWritesRefusal_IsTheBackendsOwnEnvelope()
    {
        await using var server = await StartAsync();

        var (isError, body) = await CallAsync(server, "fs_blob_write",
            ("path", "locked.bin"), ("contentBase64", Convert.ToBase64String([1, 2, 3])));

        isError.ShouldBe(true);
        body["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.PermissionDenied, body.ToJsonString());
        body["message"]!.GetValue<string>().ShouldBe("locked.bin is locked");
        body["hint"]!.GetValue<string>().ShouldBe(RefusingFileSystem.Hint);
    }
}

public sealed class RefusingFileSystem : FileSystemBackendBase
{
    public const string Hint = "List the directory to see what is there.";

    public override string FilesystemName => "refusing";

    public override string DescribeMount => "Refuses everything, each way its backend can.";

    public override Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        Task.FromResult(FsError.Fail<FsReadResult>(ToolError.Codes.NotFound, $"Path not found: {path}", Hint));

    public override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(
        string path, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        throw new FileSystemOperationException(ToolError.Result(ToolError.Codes.NotFound, $"Path not found: {path}", Hint));
#pragma warning disable CS0162 // An iterator needs a yield to be one.
        yield break;
#pragma warning restore CS0162
    }

    // Declares the ranged write, streamed as the base does, as a disk mount's is.
    public override Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(
        string path, string contentBase64, long offset, bool overwrite, bool createDirectories, CancellationToken ct) =>
        base.WriteBlobAsync(path, contentBase64, offset, overwrite, createDirectories, ct);

    public override async Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        bool overwrite, bool createDirectories, CancellationToken ct)
    {
        await Task.CompletedTask;
        throw new FileSystemOperationException(ToolError.Result(ToolError.Codes.PermissionDenied, $"{path} is locked", Hint));
    }
}
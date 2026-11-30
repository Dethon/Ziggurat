using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Exceptions;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.Mcp;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;

namespace Tests.Integration.Agents;

// Behind the approval client, the mount proxy refuses whatever would change something for a turn that
// changes nothing, however the call got to it: the model's file tools, or a sandbox command's write
// through the bridge, which no approval is asked about.
public sealed class McpFileSystemBackendChangesNothingTests : IAsyncLifetime
{
    private readonly EveryOperationMount.Calls _calls = new();
    private RunningServer _server = null!;

    public async Task InitializeAsync() => _server = await EveryOperationMount.StartAsync(_calls);

    public async Task DisposeAsync() => await _server.DisposeAsync();

    // Each way the proxy has to change anything, by the operation it makes; the blob write is said by an
    // exception, its stream having no envelope.
    private static readonly IReadOnlyDictionary<string, Func<McpFileSystemBackend, Task<string?>>> _changes =
        new Dictionary<string, Func<McpFileSystemBackend, Task<string?>>>
        {
            ["fs_create"] = async m => Code(await m.CreateAsync("a", "x", true, true, CancellationToken.None)),
            ["fs_edit"] = async m => Code(await m.EditAsync("a", [new TextEdit("a", "b")], CancellationToken.None)),
            ["fs_move"] = async m => Code(await m.MoveAsync("a", "b", CancellationToken.None)),
            ["fs_copy"] = async m => Code(await m.CopyAsync("a", "b", true, true, CancellationToken.None)),
            ["fs_delete"] = async m => Code(await m.DeleteAsync("a", CancellationToken.None)),
            ["fs_exec"] = async m => Code(await m.ExecAsync("", "rm -rf .", null, CancellationToken.None)),
            ["fs_exec bridged"] = async m => Code(await ((IBridgedExecBackend)m).ExecAsync(
                "", "rm -rf .", null, new VfsBridgeGrant("token"), CancellationToken.None)),
            ["fs_blob_write"] = async m =>
            {
                try
                {
                    await m.WriteChunksAsync("a", Chunks(), true, true, CancellationToken.None);
                    return null;
                }
                catch (FileSystemOperationException ex)
                {
                    return ex.Error.ErrorCode;
                }
            }
        };

    public static TheoryData<string> Changes => [.. _changes.Keys];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task WhatChangesSomething_IsRefused_OnlyForATurnThatChangesNothing(string change)
    {
        (await _changes[change](For(changesNothing: true))).ShouldBe(ToolError.Codes.PermissionDenied);
        _calls.Reached.ShouldBeEmpty();

        (await _changes[change](For(changesNothing: false))).ShouldBeNull();
        _calls.Reached.ShouldBe([change.Split(' ')[0]]);
    }

    // Every operation the one list says changes something is among those above.
    [Fact]
    public void EveryOperationThatChangesSomething_IsTried() =>
        _changes.Keys.Select(change => change.Split(' ')[0]).Distinct()
            .ShouldBe(FileSystemOperations.All.Where(o => o.Changes).Select(o => o.ToolName), ignoreOrder: true);

    [Fact]
    public async Task WhatReads_IsReadAsEver()
    {
        var mount = For(changesNothing: true);

        (await mount.ReadAsync("a", null, null, CancellationToken.None)).ShouldBeOfType<FsResult<FsReadResult>.Ok>();
        (await mount.InfoAsync("a", CancellationToken.None)).ShouldBeOfType<FsResult<FsInfoResult>.Ok>();
        (await mount.GlobAsync("", "*", CancellationToken.None)).ShouldBeOfType<FsResult<FsGlobResult>.Ok>();
        (await mount.ReadChunksAsync("a", CancellationToken.None).ToListAsync()).Count.ShouldBe(1);

        _calls.Reached.ShouldBe(["fs_read", "fs_info", "fs_glob", "fs_blob_read"]);
    }

    private McpFileSystemBackend For(bool changesNothing) =>
        (McpFileSystemBackend)new McpFileSystemBackend(_server.Client, EveryOperationMount.Name, advertisedOperations: null)
            .As(new ConversationContext("jonas", "conv-1", "fran", new ReplyTarget("apps", "conv-1"), ChangesNothing: changesNothing));

    private static string? Code<T>(FsResult<T> result) where T : class =>
        result is FsResult<T>.Err { Error.ErrorCode: var code } ? code : null;

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Chunks()
    {
        await Task.CompletedTask;
        yield return "a"u8.ToArray();
    }
}
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;

namespace Tests;

internal static class InProcessMounts
{
    public static IFileSystemBackend Held(this FileSystemBackendBase served) => served switch
    {
        IBridgedExecBackend bridged => new Bridged(served, bridged),
        ICallerBoundBackend bound => new Bound(served, bound),
        _ => new InProcessMount(served)
    };

    // A file whole, as a copy off the mount takes it.
    public static async Task<byte[]> BytesOfAsync(this FileSystemBackendBase served, string path)
    {
        var parts = await served.Held().ReadChunksAsync(path, CancellationToken.None).ToListAsync();
        return [.. parts.SelectMany(part => part.ToArray())];
    }

    private sealed class Bridged(FileSystemBackendBase served, IBridgedExecBackend bridged) : InProcessMount(served), IBridgedExecBackend
    {
        public Task<FsResult<FsExecResult>> ExecAsync(
            string path, string command, int? timeoutSeconds, VfsBridgeGrant grant, CancellationToken ct) =>
            bridged.ExecAsync(path, command, timeoutSeconds, grant, ct);
    }

    private sealed class Bound(FileSystemBackendBase served, ICallerBoundBackend bound) : InProcessMount(served), ICallerBoundBackend
    {
        public IFileSystemBackend As(ConversationContext? caller, string? agreed = null) => bound.As(caller, agreed);
    }
}
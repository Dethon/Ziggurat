using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;

namespace Tests.Unit.Domain.Tools.FileSystem.Bridge;

// A disk with one action file, which can be held while it makes a change and, as a real mount's call
// does, gives it up when it is cancelled.
internal sealed class ActingDisk()
    : MemoryDisk("notes", new Dictionary<string, string> { ["todo.md"] = "milk", ["act"] = "" })
{
    private readonly List<string> _actions = [];

    public TaskCompletionSource? Waits { get; init; }

    public bool Reached { get; private set; }

    public IReadOnlyList<string> Changes
    {
        get
        {
            lock (_actions)
            {
                return [.. Writes.ToArray(), .. _actions];
            }
        }
    }

    public override async Task<FsResult<FsCreateResult>> CreateAsync(
        string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        Reached = true;
        if (Waits is { } waits)
        {
            await waits.Task.WaitAsync(ct);
        }

        return await base.CreateAsync(path, content, overwrite, createDirectories, ct);
    }

    public override async Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
        path.Trim('/') == "act"
            ? new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = true, Path = path, IsDirectory = false, Executable = true })
            : await base.InfoAsync(path, ct);

    public override Task<FsResult<FsExecResult>> ExecAsync(
        string path, string command, int? timeoutSeconds, CancellationToken ct)
    {
        lock (_actions)
        {
            _actions.Add(command);
        }

        return Task.FromResult<FsResult<FsExecResult>>(new FsResult<FsExecResult>.Ok(BridgeFixtures.Ran(path)));
    }
}
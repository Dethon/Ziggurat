using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

// One call made nowhere: every mount the call resolves is seen through a view (MockedBackend) that reads as the
// mount does and judges each write as the mount's own call would be judged — the mount offers the operation, what
// is there, an edit's fit to the file as it is — then makes it nowhere, so nothing is signed or delegated either.
// The call itself runs as it always does, every gate and route of its own included; only what it reaches is the
// view. What only the mount knows (its status and message words, a file's fields, an action's words) is neither
// judged nor claimed.
//
// Applied where a call resolves as its caller, after the caller is bound so the view reads as them: a file tool's
// own resolution (ToolCaller, finding the mock on the call's own arguments under ContextKey) and the bridge's
// (VfsCall, made with one). Never ambient: a call carrying none writes for real. A built app's check makes one per
// write of its page (VfsCall) and per file tool call of its asks (MockedWrites).
public sealed class WriteMock(IReadOnlyList<FileSystemMount> mounts, long maxFileBytes)
{
    public const string ContextKey = "WriteMock";

    // The field a mocked call's answer says it with, which every reader of one reads by.
    public const string MockedField = "mocked";

    // One view per backend, so two paths on one mount still share a backend: Transfer and the bridge's rename
    // tell a move within a mount from one across two by the backend's identity.
    private readonly ConcurrentDictionary<IFileSystemBackend, IFileSystemBackend> _views =
        new(ReferenceEqualityComparer.Instance);

    private int _judged;

    public static WriteMock? Of(AIFunctionArguments? arguments) =>
        arguments?.Context?.TryGetValue(ContextKey, out var mock) == true ? mock as WriteMock : null;

    // Whether the call reached a write and judged it would have been made.
    public bool Judged => Volatile.Read(ref _judged) > 0;

    // The largest file an edit is judged against, read whole (VfsBridgeSettings).
    internal long MaxFileBytes => maxFileBytes;

    // The resolution as the call sees it under the mock. A view is never viewed again.
    public FileSystemResolution Over(FileSystemResolution resolution) =>
        resolution.Backend is MockedBackend
            ? resolution
            : resolution with
            {
                Backend = _views.GetOrAdd(resolution.Backend,
                    backend => new MockedBackend(backend, ExecReach.MountAt(mounts, resolution.MountPoint), resolution.MountPoint, this))
            };

    // The call's answer as a mocked call says it: the tool's own shape, and `mocked: true` on a success that
    // judged a write. A refusal, or a call that reached no write (a read), is answered as it came.
    public JsonNode Answered(JsonNode answer)
    {
        if (Judged && answer is JsonObject success && !(success["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var said) && !said))
        {
            success[MockedField] = true;
        }

        return answer;
    }

    internal void Judge() => Interlocked.Increment(ref _judged);
}
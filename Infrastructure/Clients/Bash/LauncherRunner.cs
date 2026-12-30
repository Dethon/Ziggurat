using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.Files;

namespace Infrastructure.Clients.Bash;

// The container's runner. The server runs as a uid of its own so a command cannot read, trace or
// kill it, which means it cannot start a command as PUID either: it asks the root launcher
// (sandbox-runtime/) over a socket only its uid may open. One connection per command, one JSON
// line each way, and hanging up is the cancellation — the launcher kills the tree when its end
// closes. Timeout, output cap and kill-tree are the launcher's to enforce, with the values
// resolved here exactly as the in-process runner resolves them.
//
// `bridgeUrl` is where the agent's exec bridge answers, as this container reaches it; with it and a
// call token, the launcher serves the call's mounts to the command at /vfs.
public class LauncherRunner(BashRunnerOptions options, string socketPath, string? bridgeUrl = null) : ICommandRunner, IKeptConversations
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly CommandCwd _cwd = new(options.ContainerRoot);

    // What the file tools wrote since the last command reached the launcher. The launcher hands
    // each to the command's user before it runs the command: the paths alone rather than a walk of
    // the whole home, whose cost grows with whatever the commands left there.
    private readonly ConcurrentDictionary<string, byte> _written = new(StringComparer.Ordinal);

    public void Wrote(string fullPath) => _written.TryAdd(fullPath, 0);

    public async Task<FsResult<FsExecResult>> RunAsync(
        string path, string command, int? timeoutSeconds, CommandSession? session, VfsBridgeGrant? bridge,
        CancellationToken cancellationToken)
    {
        // The launcher keeps each conversation's commands apart, and has no place for one of none.
        if (session is null)
        {
            return new FsResult<FsExecResult>.Err(SandboxFileSystem.NoConversation);
        }

        if (!_cwd.Resolve(path, mustExist: false).TryGetValue(out var cwd, out var unresolved))
        {
            return new FsResult<FsExecResult>.Err(unresolved);
        }

        var adopt = _written.Keys.Where(path => _written.TryRemove(path, out _)).ToList();
        var request = new LauncherRequest(
            "exec",
            session.Conversation.Segment,
            session.Workspace.Segment,
            command,
            cwd,
            CommandCwd.EffectiveTimeoutSeconds(options, timeoutSeconds),
            options.OutputCapBytes,
            options.Environment ?? new Dictionary<string, string>(),
            bridge is not null && !string.IsNullOrEmpty(bridgeUrl) ? new LauncherBridge(bridgeUrl, bridge.Token, bridge.Served) : null,
            adopt.Count > 0 ? adopt : null);

        string? answer = null;
        try
        {
            answer = await AskAsync(request, cancellationToken);
        }
        finally
        {
            // An answer means the launcher read the request, and it adopts before anything else.
            // Without one it may not have, so the paths wait for the next command; adopting twice
            // changes nothing.
            if (string.IsNullOrEmpty(answer))
            {
                adopt.ForEach(Wrote);
            }
        }

        return Interpret(answer, cwd);
    }

    // The launcher alone can list the directories that keep each conversation's own (they are closed
    // to the server), and it alone can end a session, whose first process is root's.
    public async Task<IReadOnlyList<KeptConversation>> ListAsync(CancellationToken ct)
    {
        var answer = await AskAsync(new { Do = "list" }, ct);
        var kept = Answered<LauncherKept>(answer)?.Conversations
                   ?? throw new IOException($"The sandbox launcher could not list what it keeps: {answer}");
        return [.. kept.Select(ConversationKey.TryRead).OfType<ConversationKey>().Select(conversation => new KeptConversation(conversation))];
    }

    public async Task DropAsync(ConversationKey conversation, string? household, CancellationToken ct)
    {
        var answer = await AskAsync(new { Do = "drop", Conversation = conversation.Segment }, ct);
        if (Answered<LauncherDropped>(answer) is not { Dropped: true })
        {
            throw new IOException($"The sandbox launcher could not drop {conversation}: {answer}");
        }
    }

    private static T? Answered<T>(string? answer) where T : class =>
        string.IsNullOrEmpty(answer) ? null : JsonSerializer.Deserialize<T>(answer, _json);

    // One line each way on a connection of its own. A cancelled ask hangs up, which is what tells
    // the launcher to kill a running command's tree.
    private async Task<string?> AskAsync(object request, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
        await using var stream = new NetworkStream(socket, ownsSocket: false);

        var line = JsonSerializer.Serialize(request, _json) + "\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line), cancellationToken);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        try
        {
            return await reader.ReadLineAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            socket.Shutdown(SocketShutdown.Both);
            throw;
        }
    }

    private FsResult<FsExecResult> Interpret(string? answer, string cwd)
    {
        if (string.IsNullOrEmpty(answer))
        {
            return FsError.Fail<FsExecResult>(
                ToolError.Codes.InternalError, "The sandbox launcher closed the connection without answering.");
        }

        var node = JsonSerializer.Deserialize<LauncherAnswer>(answer, _json);
        if (node is { Code: ToolError.Codes.NotFound })
        {
            return new FsResult<FsExecResult>.Err(((FsResult<string>.Err)_cwd.NotADirectory(cwd)).Error);
        }

        if (node is null || node.Error is not null || node.Stdout is null || node.Stderr is null)
        {
            return FsError.Fail<FsExecResult>(
                ToolError.Codes.InternalError,
                $"The sandbox launcher could not run the command: {node?.Error ?? answer}");
        }

        return new FsResult<FsExecResult>.Ok(new FsExecResult
        {
            Stdout = node.Stdout,
            Stderr = node.Stderr,
            ExitCode = node.TimedOut ? -1 : node.ExitCode,
            TimedOut = node.TimedOut,
            Truncated = node.Truncated,
            DurationMs = node.DurationMs,
            Cwd = _cwd.ToRootRelative(cwd)
        });
    }

    private sealed record LauncherKept(IReadOnlyList<string>? Conversations);

    private sealed record LauncherDropped(bool Dropped);

    // `Do` names the request (protocol.rs's Request): the launcher reads none that does not say.
    private sealed record LauncherRequest(
        string Do,
        string Conversation,
        string Workspace,
        string Command,
        string Cwd,
        int TimeoutSeconds,
        int OutputCapBytes,
        IReadOnlyDictionary<string, string> Env,
        LauncherBridge? Bridge,
        IReadOnlyList<string>? Adopt);

    private sealed record LauncherBridge(string Url, string Token, IReadOnlyList<string>? Served);

    private sealed record LauncherAnswer(
        string? Stdout,
        string? Stderr,
        int ExitCode,
        bool TimedOut,
        bool Truncated,
        long DurationMs,
        string? Error,
        string? Code);
}
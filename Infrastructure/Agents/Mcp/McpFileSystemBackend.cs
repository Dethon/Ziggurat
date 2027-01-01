using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Json;
using Domain.Security;
using Domain.Tools;
using Domain.Tools.FileSystem;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Agents.Mcp;

// The mount as the agent holds it: every operation is a call to the server on the other side of the
// seam. `advertisedOperations` is what that server's tool list said it can do, and it has no default
// on purpose: a caller that forgot to pass it would silently turn off the rules of every mount it
// built, which is the shape of unreachable guard ADR-0015 exists to remove. Null says "nothing
// listed" out loud.
//
// `localZone` is the zone the agent tells the model its time in (the household's), which a write's
// offset-less runAt is read in when it is delegated; a backend built outside a session takes the
// machine's. `link` is the way to the server as its session reached it (ServerLink); none for a server
// not on a tunnel. `arrivesWhole` is the mount's claim that a file written to it is at its path once all of
// it has come; one from before the claim writes each part where it belongs as it comes.
internal class McpFileSystemBackend(
    McpClient client,
    string filesystemName,
    IReadOnlySet<string>? advertisedOperations,
    ILogger? logger = null,
    TimeZoneInfo? localZone = null,
    ServerLink? link = null,
    bool arrivesWhole = false) : IFileSystemBackend, IBridgedExecBackend, ICallerBoundBackend
{
    private readonly ServerLink _link = link ?? new ServerLink();
    private readonly TimeZoneInfo _localZone = localZone ?? TimeZoneInfo.Local;

    // Who every call this view makes acts for, as the caller that asked for the view named them: a
    // file tool for the call it serves (ToolCaller, off the call's own arguments), the exec bridge for
    // the command whose operations it answers. Never read off the invocation in flight, so the mount
    // as discovered — which nobody asked for — acts for nobody.
    private ConversationContext? _caller;
    private string? _agreed;

    public IFileSystemBackend As(ConversationContext? caller, string? agreed = null)
    {
        var view = (McpFileSystemBackend)MemberwiseClone();
        (view._caller, view._agreed) = (caller, agreed);
        return view;
    }

    public string FilesystemName => filesystemName;

    public Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        CallTypedAsync<FsReadResult>("fs_read", WithFilesystem(new Dictionary<string, object?>
        {
            ["path"] = path,
            ["offset"] = offset,
            ["limit"] = limit
        }), ct);

    public async Task<FsResult<FsCreateResult>> CreateAsync(string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (LeavesALaterTurnRefused(path) is { } refused)
        {
            return new FsResult<FsCreateResult>.Err(refused);
        }

        var delegated = await DelegatedAsync(path, ct => Task.FromResult<string?>(content),
            DelegatedWrites.CreateReadsFirst(filesystemName, overwrite) ? path : null, ct);
        return Typed<FsCreateResult>("fs_create", await CallWritingAsync("fs_create", WithFilesystem(new Dictionary<string, object?>
        {
            ["path"] = path,
            ["content"] = content,
            ["overwrite"] = overwrite,
            ["createDirectories"] = createDirectories
        }), delegated, ct));
    }

    public Task<FsResult<FsMakeDirectoryResult>> MakeDirectoryAsync(string path, CancellationToken ct) =>
        advertisedOperations?.Contains(FileSystemOperations.MakeDirectory) == false
            ? Task.FromResult<FsResult<FsMakeDirectoryResult>>(
                new FsResult<FsMakeDirectoryResult>.Err(FileSystemBackendBase.NoEmptyDirectories(filesystemName)))
            : CallTypedAsync<FsMakeDirectoryResult>(
                FileSystemOperations.MakeDirectory, WithFilesystem(new Dictionary<string, object?> { ["path"] = path }), ct);

    public async Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct)
    {
        if (LeavesALaterTurnRefused(path) is { } refused)
        {
            return new FsResult<FsEditResult>.Err(refused);
        }

        // An edit is relative to what is there, so what it leaves is read first and edited here the
        // way the mount edits it; a text the edits do not fit is refused by the mount, delegation or no.
        var delegated = await DelegatedAsync(path, async ct => await TextAtAsync(path, ct) is { } current
            ? edits.Aggregate(current, (text, e) => TextEdits.ReplaceFirstOrAll(text, e.OldString, e.NewString, e.ReplaceAll))
            : null, path, ct);
        return Typed<FsEditResult>("fs_edit", await CallWritingAsync("fs_edit", WithFilesystem(new Dictionary<string, object?>
        {
            ["path"] = path,
            ["edits"] = edits.Select(e => new Dictionary<string, object?>
            {
                ["oldString"] = e.OldString,
                ["newString"] = e.NewString,
                ["replaceAll"] = e.ReplaceAll
            }).ToList()
        }), delegated, ct));
    }

    public Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
        CallTypedAsync<FsGlobResult>("fs_glob", WithFilesystem(new Dictionary<string, object?>
        {
            ["basePath"] = basePath,
            ["pattern"] = pattern
        }), ct);

    public Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path, string? directoryPath,
        string? filePattern, int maxResults, int contextLines, VfsTextSearchOutputMode outputMode, CancellationToken ct) =>
        CallTypedAsync<FsSearchResult>("fs_search", WithFilesystem(new Dictionary<string, object?>
        {
            ["query"] = query,
            ["regex"] = regex,
            ["path"] = path,
            ["directoryPath"] = directoryPath,
            ["filePattern"] = filePattern,
            ["maxResults"] = maxResults,
            ["contextLines"] = contextLines,
            ["outputMode"] = outputMode.ToString()
        }), ct);

    public async Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (LeavesALaterTurnRefused(destinationPath) is { } refused)
        {
            return new FsResult<FsMoveResult>.Err(refused);
        }

        var moved = DelegatedWrites.MovedFile(filesystemName, sourcePath);
        var delegated = moved is null
            ? null
            : await DelegatedAsync(destinationPath, ct => TextAtAsync(moved, ct), null, ct);
        return Typed<FsMoveResult>("fs_move", await CallWritingAsync("fs_move", WithFilesystem(new Dictionary<string, object?>
        {
            ["sourcePath"] = sourcePath,
            ["destinationPath"] = destinationPath,
            ["overwrite"] = overwrite,
            ["createDirectories"] = createDirectories
        }), delegated, ct));
    }

    public Task<FsResult<FsMoveMatchingResult>> MoveMatchingAsync(
        string sourcePath, string destinationPath, MoveSelection which, bool createDirectories, CancellationToken ct) =>
        LeavesALaterTurnRefused(destinationPath) is { } refused
            ? Task.FromResult<FsResult<FsMoveMatchingResult>>(new FsResult<FsMoveMatchingResult>.Err(refused))
            : CallTypedAsync<FsMoveMatchingResult>(FileSystemOperations.MoveMatching, WithFilesystem(new Dictionary<string, object?>
            {
                ["sourcePath"] = sourcePath,
                ["destinationPath"] = destinationPath,
                ["patterns"] = which.Patterns,
                ["where"] = which.Where,
                ["createDirectories"] = createDirectories
            }), ct);

    public Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) =>
        CallTypedAsync<FsRemoveResult>("fs_delete", WithFilesystem(new Dictionary<string, object?>
        {
            ["path"] = path
        }), ct);

    public Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
        CallTypedAsync<FsInfoResult>("fs_info", WithFilesystem(new Dictionary<string, object?>
        {
            ["path"] = path
        }), ct);

    public Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct) =>
        CallTypedAsync<FsExecResult>("fs_exec", WithFilesystem(new Dictionary<string, object?>
        {
            ["path"] = path,
            ["command"] = command,
            ["timeoutSeconds"] = timeoutSeconds
        }), ct);

    public Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct) =>
        CallTypedAsync<FsQueryResult>("fs_query", WithFilesystem(new Dictionary<string, object?>
        {
            ["path"] = path,
            ["sql"] = sql,
            ["maxRows"] = maxRows
        }), ct);

    // The same fs_exec, with this call's token beside the conversation context on `_meta`: the
    // schema the server reflects stays as it is, and the token reaches nothing but the server.
    public async Task<FsResult<FsExecResult>> ExecAsync(
        string path, string command, int? timeoutSeconds, VfsBridgeGrant grant, CancellationToken ct)
    {
        var node = await CallToolWithMetaAsync("fs_exec", WithFilesystem(new Dictionary<string, object?>
        {
            ["path"] = path,
            ["command"] = command,
            ["timeoutSeconds"] = timeoutSeconds
        }), new JsonObject { [VfsBridgeGrant.MetaKey] = grant.ToMeta() }, ct);
        return Typed<FsExecResult>("fs_exec", node);
    }

    public Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
        bool overwrite, bool createDirectories, CancellationToken ct) =>
        CallTypedAsync<FsCopyResult>("fs_copy", WithFilesystem(new Dictionary<string, object?>
        {
            ["sourcePath"] = sourcePath,
            ["destinationPath"] = destinationPath,
            ["overwrite"] = overwrite,
            ["createDirectories"] = createDirectories
        }), ct);

    // The one operation the proxy answers for itself. Its default is inverted like the backend
    // base's: a server advertises exactly what its backend overrides, so a mount that never
    // registered the check has no rule to state, and silence is "allowed" rather than "refused".
    // Failing closed instead would block every cross-mount move out of the vault, the sandbox and
    // the timers, none of which will ever have a rule.
    public Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct) =>
        advertisedOperations?.Contains(FileSystemOperations.MoveOutCheck) == true
            ? CallTypedAsync<FsMoveOutCheckResult>(FileSystemOperations.MoveOutCheck,
                WithFilesystem(new Dictionary<string, object?> { ["path"] = path }), ct)
            : Task.FromResult(FsMoveOutCheckResult.Allow(path));

    public Task<FsResult<FsPreviewResult>> PreviewAsync(AskedCall call, CancellationToken ct) =>
        advertisedOperations?.Contains(FileSystemOperations.Preview) == true
            ? CallTypedAsync<FsPreviewResult>(FileSystemOperations.Preview, WithFilesystem(new Dictionary<string, object?>
            {
                ["operation"] = call.Operation,
                ["path"] = call.Path,
                ["command"] = call.Command,
                ["content"] = call.Content,
                ["overwrite"] = call.Overwrite,
                ["edits"] = call.Edits
            }), ct)
            : Task.FromResult(FsPreviewResult.AsWritten(call.Path));

    // A server that advertised its operations and left the byte stream out has none: the stream
    // answers as a backend without it does, rather than asking the wire for a tool the server never
    // registered — which comes back as an internal error, and made every read through the shell of
    // a rendered mount an EIO instead of the text the mount renders.
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(string path, CancellationToken ct) =>
        ReadChunksFromAsync(path, 0, ct);

    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksFromAsync(string path, long offset, CancellationToken ct) =>
        Lacks(FileSystemBackendBase.BlobReadOperation)
            ? throw new NotSupportedException(FileSystemBackendBase.UnsupportedMessage(filesystemName, FileSystemBackendBase.BlobReadOperation))
            : ReadChunksOverTheWireAsync(path, Math.Max(offset, 0), ct);

    public Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        bool overwrite, bool createDirectories, CancellationToken ct) =>
        Lacks(FileSystemBackendBase.BlobWriteOperation)
            ? throw new NotSupportedException(FileSystemBackendBase.UnsupportedMessage(filesystemName, FileSystemBackendBase.BlobWriteOperation))
            : WriteChunksOverTheWireAsync(path, chunks, overwrite, createDirectories, ct);

    private bool Lacks(string operation) =>
        advertisedOperations is not null && !advertisedOperations.Contains($"fs_{operation}");

    private async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksOverTheWireAsync(
        string path, long offset, [EnumeratorCancellation] CancellationToken ct)
    {
        const int chunkSize = 256 * 1024;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var node = await CallToolAsync("fs_blob_read", WithFilesystem(new Dictionary<string, object?>
            {
                ["path"] = path,
                ["offset"] = offset,
                ["length"] = chunkSize
            }), ct);

            var blobError = ToolErrorResult.FromEnvelope(node);
            if (blobError is not null)
            {
                throw Refused("fs_blob_read", blobError);
            }

            var bytes = Convert.FromBase64String(node["contentBase64"]!.GetValue<string>());
            if (bytes.Length > 0)
            {
                offset += bytes.Length;
                yield return bytes;
            }

            if (node["eof"]!.GetValue<bool>())
            {
                yield break;
            }

            if (bytes.Length == 0)
            {
                // Defensive: server reported !eof but sent nothing — break to avoid infinite loop.
                yield break;
            }
        }
    }

    private async Task<long> WriteChunksOverTheWireAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        bool overwrite, bool createDirectories, CancellationToken ct)
    {
        long written = 0;
        try
        {
            await foreach (var part in BlobPart.OfAsync(path, chunks, overwrite, createDirectories, ct))
            {
                var node = await CallToolAsync("fs_blob_write", WithFilesystem(new Dictionary<string, object?>
                {
                    ["path"] = part.Path,
                    ["contentBase64"] = part.ContentBase64,
                    ["offset"] = part.Offset,
                    ["overwrite"] = part.Overwrite,
                    ["createDirectories"] = part.CreateDirectories,
                    ["transfer"] = part.Transfer,
                    ["last"] = part.Last
                }), ct);

                if (ToolErrorResult.FromEnvelope(node) is { } blobError)
                {
                    throw Refused("fs_blob_write", blobError);
                }

                written = part.End;
            }
        }
        catch (Exception ex) when (written > 0 && !arrivesWhole && ex is not OperationCanceledException)
        {
            throw new FileSystemOperationException(LeavingHalf(ex));
        }

        return written;
    }

    // In the message, which is all a directory's transfer tells of one file in it.
    private static ToolErrorResult LeavingHalf(Exception cut)
    {
        var error = cut is FileSystemOperationException refused ? refused.Error : ToolError.Result(ToolError.CodeFor(cut), cut.Message);
        return error with
        {
            Message = $"{error.Message.TrimEnd('.')}. Half of the file may remain at the destination, over what was there before."
        };
    }

    // The server refused, and the chunk operations are streams with no envelope to say so in. The
    // refusal travels as the typed exception so the far end's code and retryability reach
    // VfsCopyTool intact — flattening it left a permanent denial looking retryable.
    private static FileSystemOperationException Refused(string toolName, ToolErrorResult error) =>
        new(error with { Message = $"{toolName} failed: {error.Message}" });

    // A built app's ask writes nothing a later turn acts on (DelegatedWrites.MayBeLeftBy), however the write
    // got here: the model's file tool is refused before it runs, and this holds for a sandbox command's write
    // through the bridge too, so nothing is stored to fire later, as the viewer or as nobody. A page's own
    // write is no turn's, and what it leaves fires as its viewer.
    private ToolErrorResult? LeavesALaterTurnRefused(string path) =>
        DelegatedWrites.Delegates(filesystemName, path) && !DelegatedWrites.MayBeLeftBy(_caller)
            ? ToolError.PermissionDenied(
                $"{path} would start a later turn as the person, which an app's request cannot leave behind, so it was not written.",
                "Carry on without it: answer with what you have, or say it could not be done.")
            : null;

    // What a write by a person's turn delegates, said to the signing transport under the agent's own
    // request key; the transport signs it as whoever the call acts for (SigningClientTransport). Asked
    // only of a mount whose writes raise later turns, and only for a call acting for a person: nobody
    // delegates nothing, so a turn of nobody's reads nothing first.
    private async Task<JsonObject?> DelegatedAsync(
        string path, Func<CancellationToken, Task<string?>> written, string? existingAt, CancellationToken ct)
    {
        var caller = _caller;
        if (!DelegatedWrites.Delegates(filesystemName, path) || CallIdentity.Of(caller).Account is null
            || await written(ct) is not { } text)
        {
            return null;
        }

        var existing = existingAt is null ? null : await TextAtAsync(existingAt, ct);
        return DelegatedWrites.Of(filesystemName, path, text, existing, caller, _localZone) is { } what
            ? new JsonObject
            {
                [ChannelProtocol.DelegateMetaKey] = JsonSerializer.SerializeToNode(what, ChannelProtocol.SerializerOptions)
            }
            : null;
    }

    private Task<JsonNode> CallWritingAsync(
        string toolName, Dictionary<string, object?> args, JsonObject? delegated, CancellationToken ct) =>
        delegated is null ? CallToolAsync(toolName, args, ct) : CallToolWithMetaAsync(toolName, args, delegated, ct);

    private async Task<string?> TextAtAsync(string path, CancellationToken ct) =>
        await ReadAsync(path, null, null, ct) is FsResult<FsReadResult>.Ok { Value.Content: var content }
            ? DelegatedWrites.FileText(filesystemName, content)
            : null;

    private Dictionary<string, object?> WithFilesystem(Dictionary<string, object?> args)
    {
        args["filesystem"] = filesystemName;
        return args;
    }

    private async Task<FsResult<T>> CallTypedAsync<T>(
        string toolName, Dictionary<string, object?> args, CancellationToken ct) where T : class =>
        Typed<T>(toolName, await CallToolAsync(toolName, args, ct));

    private static FsResult<T> Typed<T>(string toolName, JsonNode node) where T : class
    {
        var error = ToolErrorResult.FromEnvelope(node);
        if (error is not null)
        {
            return new FsResult<T>.Err(error);
        }

        var value = node.Deserialize<T>(FsResultContract.ValidationOptions)
            ?? throw new InvalidOperationException($"Failed to deserialize '{toolName}' payload.");
        return new FsResult<T>.Ok(value);
    }

    // The turn's conversation context rides this hop as `_meta`, exactly as QualifiedMcpTool stamps
    // a tool the model calls directly: a mount that answers by who is calling — the Home Assistant
    // watches record their creating agent — sees the same context either way. Without it the first
    // watch written in prod was refused for carrying no caller.
    protected internal virtual Task<JsonNode> CallToolAsync(string toolName, Dictionary<string, object?> args, CancellationToken ct) =>
        CallToolWithMetaAsync(toolName, args, null, ct);

    private async Task<JsonNode> CallToolWithMetaAsync(
        string toolName, Dictionary<string, object?> args, JsonObject? extraMeta, CancellationToken ct)
    {
        var meta = ConversationContextMeta.Build(_caller);
        if (extraMeta is not null)
        {
            meta ??= new JsonObject();
            foreach (var (key, value) in extraMeta.ToList())
            {
                extraMeta.Remove(key);
                meta[key] = value;
            }
        }

        if (_agreed is not null)
        {
            meta ??= new JsonObject();
            meta[ChannelProtocol.AgreedMetaKey] = _agreed;
        }

        // The server away — a household's tunnel closed, a container down — is not the mount lacking
        // the operation: another mount is not the remedy. What became of the call is said no further
        // than it is known: "not done" invites a model to run a command a second time.
        var subject = $"The server of the '{filesystemName}' filesystem";
        var changes = FileSystemOperations.CanChange(toolName);
        CallToolResult result;
        try
        {
            var (answer, away) = await _link.SendAsync(
                subject,
                changes,
                call => client.CallToolAsync(new CallToolRequestParams
                {
                    Name = toolName,
                    Arguments = args.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value)),
                    Meta = meta
                }, call).AsTask(),
                ct);
            if (away is not null)
            {
                return away.ToNode();
            }

            result = answer!;
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError
                                                  or HttpRequestError.NameResolutionError
                                                  or HttpRequestError.SecureConnectionError)
        {
            return ServerLink.Unreachable(subject, ex.Message).ToNode();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return ServerLink.Lost(subject, $"stopped answering ({ex.Message})", changes).ToNode();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Client-side dispatch failure: the call never reached the server's
            // AddCallToolFilter (e.g. tool not registered, schema mismatch, transport error).
            // Server-side rejections arrive as result.IsError=true with an envelope payload
            // and are handled below.
            return ToolError.Create(
                ToolError.Codes.UnsupportedOperation,
                $"The '{filesystemName}' filesystem does not support the '{toolName}' operation. " +
                $"This tool is not available on this filesystem backend. Details: {ex.Message}",
                hint: "Pick a different mount or a different operation.");
        }

        return InterpretResult(result, toolName);
    }

    // The shipped servers' call-tool filter always answers JSON, but an SDK-generated rejection or
    // a third-party server can answer plain text or nothing at all — this layer's promise is the
    // envelope at every exit, so a text that does not parse is handled, never thrown.
    internal JsonNode InterpretResult(CallToolResult result, string toolName)
    {
        var text = string.Join("\n", result.Content
            .OfType<TextContentBlock>()
            .Select(c => c.Text));

        var parsed = TryParse(text);

        if (result.IsError == true)
        {
            return ToolErrorResult.IsErrorEnvelope(parsed)
                ? parsed!
                : ToolError.Create(
                    ToolError.Codes.InternalError,
                    $"Error calling '{toolName}' on the '{filesystemName}' filesystem: {text}");
        }

        if (parsed is null)
        {
            return MalformedPayload(toolName, "the response is not JSON");
        }

        return FsResultContract.TryValidate(toolName, parsed, out var validationError)
            ? parsed
            : MalformedPayload(toolName, validationError);
    }

    private JsonNode MalformedPayload(string toolName, string? detail)
    {
        logger?.LogWarning(
            "Filesystem '{Filesystem}' returned a malformed '{Tool}' payload: {Error}",
            filesystemName, toolName, detail);

        return ToolError.Create(
            ToolError.Codes.InternalError,
            $"The '{filesystemName}' filesystem returned a malformed '{toolName}' payload " +
            "that does not match the expected schema.",
            hint: "This is a backend bug; the payload was rejected to protect the conversation.");
    }

    private static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(HalfCharacters.Replaced(text));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
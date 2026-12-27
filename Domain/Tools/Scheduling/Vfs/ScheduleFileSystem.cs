using System.Globalization;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;

namespace Domain.Tools.Scheduling.Vfs;

public sealed class ScheduleFileSystem(
    IScheduleStore store,
    IAgentCatalog unprovenAgents,
    ICronValidator cronValidator,
    TimeProvider timeProvider,
    TimeSpan? regexMatchTimeout = null) : FileSystemBackendBase
{
    public const string Name = "schedules";

    // Who is writing: every write records that turn's principal, and keeps the delegation the agent
    // signed for it — or none, when the write carried none — which is what the schedule's fire acts
    // as. The server's one instance has no caller, and the registrar asks for a view per call.
    private ConversationContext? _caller;
    private string? _delegation;

    // The household the call's verified identity names (the call token's, CallTurn): the only
    // household whose schedules this view lists, reads and writes. A call acting for nobody names
    // none, and sees no schedule and may write none.
    private string? _household;

    // That household as the call proved it, whose settings say the zone its schedules are read in: a
    // bare runAt, a cron and every time the files show. A call for nobody reads them in the server's.
    private ICallHousehold? _householdOfCall;

    // The agents whose directories the call sees: its household's own, as the call proved it (the
    // accounts service's agent-names view), so one household is never shown another's agents nor
    // refused a schedule for an agent of its own. The catalogue the server was registered keeps only a
    // stack with no accounts service to ask (a call whose household cannot be asked: the eval's, a
    // unit's); a call for nobody sees no schedule whichever it reads.
    private async Task<IAgentCatalog> AgentsAsync(CancellationToken ct) =>
        _householdOfCall is { } household
            ? new HouseholdAgentCatalog(await household.AgentNamesAsync(ct))
            : unprovenAgents;

    // A shallow copy with the caller swapped, as WatchFileSystem does: the copy carries every
    // dependency this mount was built with, and the store is shared by reference.
    public override FileSystemBackendBase For(FileSystemCaller caller)
    {
        var view = (ScheduleFileSystem)MemberwiseClone();
        view._caller = caller.Conversation;
        view._delegation = caller.Delegation;
        view._household = caller.Conversation?.Identity?.TenantId is { Length: > 0 } household ? household : null;
        view._householdOfCall = caller.Household;
        return view;
    }

    public override string FilesystemName => Name;

    public override TextEditMatching EditMatching => TextEditMatching.First;

    protected override TimeSpan SearchMatchTimeout => regexMatchTimeout ?? base.SearchMatchTimeout;

    // Served per session, before any call names a household, so it names no zone: local time.
    public override string DescribeMount => MountDescription;

    // The words the model reads about each operation, next to the behaviour they describe. They
    // name the mount's real files, which is what makes the schedules surface usable without a probe.
    public override string DescribeGlob =>
        "Lists schedule filesystem entries matching a glob under basePath. `*` matches one "
        + "path segment, `**` recurses, `?` one char, `{a,b}` brace alternation. A trailing slash "
        + "(e.g. `*/`) lists directories only; otherwise files and directories both match, with "
        + "directory results marked by a trailing slash.";

    public override string DescribeInfo => "Get info about a schedule filesystem path";

    public override string DescribeRead =>
        "Read a schedule filesystem file (schedule.json/status.json/agent_info.json); run_now is an "
        + "action, run with exec, never read";

    public override string DescribeSearch =>
        "Searches schedule.json content across schedules. Scope with directoryPath (e.g. /<agentId>) "
        + "or path (a single schedule); omit both to search every schedule. Supports regex, "
        + "filePattern, maxResults, contextLines, and outputMode (content|filesOnly) like the other "
        + "filesystems.";

    public override string DescribeCreate =>
        "Create a schedule: fs_create /<agentId>/<descriptive-id>/schedule.json with JSON "
        + "{prompt, cron|runAt, userId?, deliverTo?}";

    public override string DescribeEdit => "Edit a schedule.json (prompt/timing/deliverTo)";

    public override string DescribeDelete => "Delete a schedule directory";

    public override string DescribeMove =>
        "Reassign a schedule to another agent or rename it: move /<agent>/<id> to /<agent2>/<id2>";

    public override string DescribeExec =>
        "Run a schedule action. path is the schedule DIRECTORY (e.g. /jonas/my-schedule); command "
        + "is './run_now' to fire it immediately. Not a shell — anything other than ./run_now "
        + "returns exit 127.";

    private static readonly JsonSerializerOptions _json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions _parseOptions = new() { PropertyNameCaseInsensitive = true };

    // Glob matches the same semantics as every other filesystem: the pattern (relative to basePath)
    // filters the schedule tree, `*`/`**`/`?`/`{a,b}` behave as documented, a trailing slash lists
    // directories only, and directory results are marked with a trailing slash.
    public override async Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct)
    {
        if (!GlobPrologue(basePath, pattern).TryGetValue(out var scope, out var invalidPattern))
        {
            return new FsResult<FsGlobResult>.Err(invalidPattern);
        }

        var (dirsOnly, matches) = scope;
        var all = await HouseholdSchedulesAsync(ct);

        var agents = await AgentsAsync(ct);
        var dirs = ScheduleTree.Directories(agents, all).Where(matches).Select(p => $"/{p}/");
        if (dirsOnly)
        {
            return Glob(pattern, () => dirs.OrderBy(p => p, StringComparer.Ordinal).ToList());
        }

        var files = ScheduleTree.Files(agents, all).Where(matches).Select(p => $"/{p}");
        return Glob(
            pattern,
            () => dirs.Concat(files).OrderBy(p => p, StringComparer.Ordinal).ToList(),
            entry => SchedulePath.Parse(entry).Kind == ScheduleNodeKind.RunNowFile);
    }

    public override async Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct)
    {
        var node = SchedulePath.Parse(path);
        var exists = await NodeExistsAsync(node, ct);
        var isDir = node.Kind is ScheduleNodeKind.Root or ScheduleNodeKind.AgentDir or ScheduleNodeKind.ScheduleDir;
        return new FsResult<FsInfoResult>.Ok(new FsInfoResult
        {
            Exists = exists,
            Path = path,
            IsDirectory = exists ? isDir : null,
            Executable = exists && node.Kind == ScheduleNodeKind.RunNowFile
        });
    }

    public override async Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct)
    {
        var node = SchedulePath.Parse(path);
        // offset/limit are unused: schedule files are small JSON blobs, always returned whole (Truncated = false).
        var agents = await AgentsAsync(ct);
        string content;
        switch (node.Kind)
        {
            case ScheduleNodeKind.AgentInfoFile when agents.Get(node.AgentId!) is { } info:
                content = JsonSerializer.Serialize(info, _json);
                break;
            case ScheduleNodeKind.ScheduleFile when await GetScheduleAsync(node, ct) is { } s:
                content = RenderSpec(s, await ZoneAsync(ct));
                break;
            case ScheduleNodeKind.StatusFile when await GetScheduleAsync(node, ct) is { } s:
                content = RenderStatus(s, await ZoneAsync(ct));
                break;
            case ScheduleNodeKind.RunNowFile when await GetScheduleAsync(node, ct) is not null:
                return ExecutableOnly<FsReadResult>(path, SchedulePath.RunNowFileName);
            default:
                return NotFound<FsReadResult>(path);
        }

        return new FsResult<FsReadResult>.Ok(new FsReadResult
        {
            FilePath = path,
            Content = content,
            TotalLines = content.Split('\n').Length,
            Truncated = false
        });
    }

    // fs_search follows the standard VFS convention: it scans each schedule's searchable schedule.json
    // content line-by-line, honoring regex, scope (path/directoryPath), filePattern, maxResults,
    // contextLines, and the Content/FilesOnly output shape — identical to the file-backed backends.
    public override async Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path,
        string? directoryPath, string? filePattern, int maxResults, int contextLines,
        VfsTextSearchOutputMode outputMode, CancellationToken ct)
    {
        var scope = path ?? directoryPath;

        if (!CompileFilePattern(filePattern).TryGetValue(out var admits, out var patternError))
        {
            return new FsResult<FsSearchResult>.Err(patternError);
        }

        // schedule.json is the only searchable file per schedule, so a filePattern either includes it
        // (search the scoped schedules) or excludes it entirely (nothing to search).
        var scoped = admits(SchedulePath.ScheduleFileName)
            ? await ScopeSchedulesAsync(scope, ct)
            : [];
        var zone = scoped.Count > 0 ? await ZoneAsync(ct) : timeProvider.LocalTimeZone;

        return await SearchNodesAsync(
            scoped,
            (schedule, _) => ValueTask.FromResult<(string, string?)>(
                ($"/{schedule.AgentId}/{schedule.Id}/{SchedulePath.ScheduleFileName}", RenderSpec(schedule, zone))),
            new FsSearchScan
            {
                Query = query,
                Regex = regex,
                Path = scope ?? "/",
                MaxResults = maxResults,
                ContextLines = contextLines,
                OutputMode = outputMode
            },
            ct);
    }

    // Restricts the searched set to the requested scope: a single schedule (file/dir path), one
    // agent's schedules (agent dir), or everything (root / null). An unknown path scopes to nothing.
    private async Task<IReadOnlyList<Schedule>> ScopeSchedulesAsync(string? scope, CancellationToken ct)
    {
        var all = await HouseholdSchedulesAsync(ct);
        if (string.IsNullOrWhiteSpace(scope))
        {
            return all;
        }

        var node = SchedulePath.Parse(scope);
        var agents = await AgentsAsync(ct);
        return node.Kind switch
        {
            ScheduleNodeKind.Root => all,
            ScheduleNodeKind.AgentDir when agents.Exists(node.AgentId!) =>
                all.Where(s => s.AgentId == node.AgentId).ToList(),
            ScheduleNodeKind.ScheduleDir or ScheduleNodeKind.ScheduleFile
                or ScheduleNodeKind.StatusFile or ScheduleNodeKind.RunNowFile =>
                all.Where(s => s.AgentId == node.AgentId && s.Id == node.ScheduleId).ToList(),
            _ => []
        };
    }

    private static string RenderSpec(Schedule s, TimeZoneInfo zone) => JsonSerializer.Serialize(new
    {
        prompt = s.Prompt,
        cron = s.CronExpression,
        runAt = ToZone(s.RunAt, zone),
        userId = s.UserId,
        deliverTo = s.DeliverTo
    }, _json);

    private static string RenderStatus(Schedule s, TimeZoneInfo zone) => JsonSerializer.Serialize(new
    {
        createdAt = ToZone(s.CreatedAt, zone),
        lastRunAt = ToZone(s.LastRunAt, zone),
        nextRunAt = ToZone(s.NextRunAt, zone)
    }, _json);

    // Asked only by what reads or writes a time, so listing and deleting never wait on the accounts
    // service; the reader keeps the answer, so one call asks it once at most.
    private Task<TimeZoneInfo> ZoneAsync(CancellationToken ct) => _householdOfCall.ZoneAsync(timeProvider.LocalTimeZone, ct);

    private async Task<Schedule?> GetScheduleAsync(ScheduleNode node, CancellationToken ct)
    {
        if (node.AgentId is null || node.ScheduleId is null || !(await AgentsAsync(ct)).Exists(node.AgentId))
        {
            return null;
        }

        var s = await FindAsync(node.ScheduleId, ct);
        return s is not null && s.AgentId == node.AgentId ? s : null;
    }

    private Task<IReadOnlyList<Schedule>> HouseholdSchedulesAsync(CancellationToken ct) =>
        _household is { } household ? store.ListAsync(household, ct) : Task.FromResult<IReadOnlyList<Schedule>>([]);

    private Task<Schedule?> FindAsync(string id, CancellationToken ct) =>
        _household is { } household ? store.GetAsync(household, id, ct) : Task.FromResult<Schedule?>(null);

    private async Task<bool> NodeExistsAsync(ScheduleNode node, CancellationToken ct) => node.Kind switch
    {
        ScheduleNodeKind.Root => true,
        ScheduleNodeKind.AgentDir or ScheduleNodeKind.AgentInfoFile => (await AgentsAsync(ct)).Exists(node.AgentId!),
        ScheduleNodeKind.ScheduleDir or ScheduleNodeKind.ScheduleFile
            or ScheduleNodeKind.StatusFile or ScheduleNodeKind.RunNowFile => await GetScheduleAsync(node, ct) is not null,
        _ => false
    };

    public override async Task<FsResult<FsCreateResult>> CreateAsync(string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        var node = SchedulePath.Parse(path);
        // A schedule directory holds exactly one file, so a body written to `/<agentId>/<id>`
        // can only mean that file: the same create, spelled without the suffix the mount
        // documents. Refusing it bought nothing but a second call with the suffix on.
        if (node.Kind == ScheduleNodeKind.ScheduleDir && !node.ScheduleId!.Contains('.'))
        {
            path = $"/{node.AgentId}/{node.ScheduleId}/{SchedulePath.ScheduleFileName}";
            node = SchedulePath.Parse(path);
        }

        if (node.Kind == ScheduleNodeKind.RunNowFile && await NodeExistsAsync(node, ct))
        {
            return ExecutableOnly<FsCreateResult>(path, SchedulePath.RunNowFileName);
        }

        if (node.Kind != ScheduleNodeKind.ScheduleFile || node.AgentId is null || node.ScheduleId is null)
        {
            return Invalid<FsCreateResult>($"Create a schedule at /<agentId>/<scheduleId>/schedule.json (got '{path}')");
        }

        if (!(await AgentsAsync(ct)).Exists(node.AgentId))
        {
            return new FsResult<FsCreateResult>.Err(Error(ToolError.Codes.NotFound, $"Unknown agent '{node.AgentId}'"));
        }

        if (_household is not { } household)
        {
            return new FsResult<FsCreateResult>.Err(Error(
                ToolError.Codes.PermissionDenied, "A schedule is kept for a household, and this call acts for none"));
        }

        // Schedules use a unique-id model: create always rejects an existing id regardless of `overwrite`. Use fs_edit to modify an existing schedule.
        if (await store.GetAsync(household, node.ScheduleId, ct) is not null)
        {
            return AlreadyExists<FsCreateResult>(node.ScheduleId);
        }

        var spec = ParseSpec(content, out var specError);
        if (specError is not null)
        {
            return new FsResult<FsCreateResult>.Err(specError);
        }

        var zone = await ZoneAsync(ct);
        var validation = ValidateSpec(spec!, null, zone);
        if (validation is not null)
        {
            return new FsResult<FsCreateResult>.Err(validation);
        }

        spec = spec! with { RunAt = spec.RunAt is { } r ? ToUtc(r, zone) : null };

        var schedule = new Schedule
        {
            Id = node.ScheduleId,
            TenantId = household,
            AgentId = node.AgentId,
            Prompt = spec!.Prompt!,
            CronExpression = spec.Cron,
            RunAt = spec.RunAt,
            UserId = spec.UserId,
            CreatedBy = Principal.Of(_caller),
            Delegation = _delegation,
            DeliverTo = spec.DeliverTo,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
            NextRunAt = ComputeNextRunAt(spec, zone)
        };

        if (!await store.CreateAsync(schedule, ct))
        {
            return AlreadyExists<FsCreateResult>(node.ScheduleId);
        }

        return new FsResult<FsCreateResult>.Ok(new FsCreateResult
        {
            Status = "created", FilePath = path, Size = content.Length.ToString(), Lines = content.Split('\n').Length,
            Note = NextRun(schedule, zone)
        });
    }

    public override async Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct)
    {
        var node = SchedulePath.Parse(path);
        if (node.Kind != ScheduleNodeKind.ScheduleFile)
        {
            return await RejectWriteAsync<FsEditResult>(node, path, ct);
        }

        return await RewriteAsync(node, path, existing => EditedAsync(existing, path, edits, ct), ct);
    }

    private async Task<FsResult<Rewritten<FsEditResult>>> EditedAsync(
        Schedule existing, string path, IReadOnlyList<TextEdit> edits, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        if (!TextEdits.Apply(RenderSpec(existing, zone), edits).TryGetValue(out var applied, out var unmatched))
        {
            return new FsResult<Rewritten<FsEditResult>>.Err(unmatched);
        }

        var spec = ParseSpec(applied.Text, out var specError);
        if (specError is not null)
        {
            return new FsResult<Rewritten<FsEditResult>>.Err(specError);
        }

        var validation = ValidateSpec(spec!, existing.CronExpression, zone);
        if (validation is not null)
        {
            return new FsResult<Rewritten<FsEditResult>>.Err(validation);
        }

        spec = spec! with { RunAt = spec.RunAt is { } r ? ToUtc(r, zone) : null };

        // Only recompute the next fire when the timing actually changes; a prompt-only edit must
        // not push out (or skip) an already-scheduled run by recomputing NextRunAt from "now".
        var timingChanged = spec.Cron != existing.CronExpression || spec.RunAt != existing.RunAt;

        var updated = existing with
        {
            Prompt = spec.Prompt!,
            CronExpression = spec.Cron,
            RunAt = spec.RunAt,
            UserId = spec.UserId,
            CreatedBy = Principal.Of(_caller),
            Delegation = _delegation,
            DeliverTo = spec.DeliverTo,
            NextRunAt = timingChanged ? ComputeNextRunAt(spec, zone) : existing.NextRunAt
        };

        return Rewrite(updated, new FsEditResult
        {
            Status = "edited", FilePath = path, TotalOccurrencesReplaced = applied.Total, Note = NextRun(updated, zone),
            Edits = applied.Details
        });
    }

    public override async Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        var src = SchedulePath.Parse(sourcePath);
        var dst = SchedulePath.Parse(destinationPath);
        if (src.Kind != ScheduleNodeKind.ScheduleDir || dst.Kind != ScheduleNodeKind.ScheduleDir)
        {
            return await NodeExistsAsync(src, ct) && RefuseFixedFile<FsMoveResult>(src.Kind, sourcePath) is { } refusal
                ? refusal
                : Invalid<FsMoveResult>("Move a schedule dir to /<agentId>/<scheduleId>");
        }

        return await RewriteAsync(src, sourcePath, async existing => (await AgentsAsync(ct)).Exists(dst.AgentId!)
            ? Rewrite(
                existing with
                {
                    Id = dst.ScheduleId!,
                    AgentId = dst.AgentId!,
                    CreatedBy = Principal.Of(_caller),
                    Delegation = _delegation
                },
                new FsMoveResult
                {
                    Status = "moved", Message = "reassigned", Source = sourcePath, Destination = destinationPath
                })
            : new FsResult<Rewritten<FsMoveResult>>.Err(Error(ToolError.Codes.NotFound, $"Unknown agent '{dst.AgentId}'")), ct);
    }

    // What a write makes of a schedule, and what it answers once that is kept.
    private sealed record Rewritten<T>(Schedule Now, T Answer) where T : class;

    private static FsResult<Rewritten<T>> Rewrite<T>(Schedule now, T answer) where T : class =>
        new FsResult<Rewritten<T>>.Ok(new Rewritten<T>(now, answer));

    // A schedule is read, changed and written back only over what was read. A fire or another write in between has it
    // read and changed again: written back all the same, it would be due again at the time that just fired. A fire is
    // handed over in milliseconds, so one waited out this long is a server that died holding it.
    private const int MaxRewrites = 20;
    private static readonly TimeSpan _betweenRewrites = TimeSpan.FromMilliseconds(50);

    private async Task<FsResult<T>> RewriteAsync<T>(
        ScheduleNode node, string path, Func<Schedule, Task<FsResult<Rewritten<T>>>> rewrite, CancellationToken ct) where T : class
    {
        for (var attempt = 0; attempt < MaxRewrites; attempt++)
        {
            if (await GetScheduleAsync(node, ct) is not { } existing)
            {
                return NotFound<T>(path);
            }

            if (!(await rewrite(existing)).TryGetValue(out var rewritten, out var refused))
            {
                return new FsResult<T>.Err(refused);
            }

            switch (await store.ReplaceAsync(existing, rewritten.Now, ct))
            {
                case ScheduleReplaced.Replaced:
                    return new FsResult<T>.Ok(rewritten.Answer);
                case ScheduleReplaced.Taken:
                    return AlreadyExists<T>(rewritten.Now.Id);
            }

            await Task.Delay(_betweenRewrites, ct);
        }

        return new FsResult<T>.Err(ToolError.Result(ToolError.Codes.TransientDependency,
            $"Schedule '{node.ScheduleId}' is being fired just now, so nothing was changed.", "Make the same call again in a moment."));
    }

    private static FsResult<T> AlreadyExists<T>(string id) where T : class =>
        new FsResult<T>.Err(Error(ToolError.Codes.AlreadyExists, $"Schedule '{id}' already exists"));

    public override async Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct)
    {
        var node = SchedulePath.Parse(path);
        if (node.Kind != ScheduleNodeKind.ScheduleDir)
        {
            return await RejectWriteAsync<FsRemoveResult>(node, path, ct);
        }

        if (await GetScheduleAsync(node, ct) is not { } existing)
        {
            return NotFound<FsRemoveResult>(path);
        }

        await store.DeleteAsync(existing.TenantId, existing.Id, ct);
        return new FsResult<FsRemoveResult>.Ok(new FsRemoveResult
        {
            Status = "deleted", Message = "removed", OriginalPath = path, TrashPath = ""
        });
    }

    public override async Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct)
    {
        var node = SchedulePath.Parse(path);
        if (node.Kind is not (ScheduleNodeKind.ScheduleDir or ScheduleNodeKind.RunNowFile) || await GetScheduleAsync(node, ct) is null)
        {
            return NotFound<FsExecResult>(path);
        }

        var trimmed = WithoutDotSlash(command.Trim());

        // Split the two refusals apart the way the timers mount does: a flag on the right action
        // is a different mistake from the wrong action, and one message for both sends a model
        // looking for a file that is already under its hand.
        if (trimmed != SchedulePath.RunNowFileName)
        {
            var script = trimmed.Split(' ', 2)[0];

            return Exec(
                "",
                script == SchedulePath.RunNowFileName
                    ? $"{SchedulePath.RunNowFileName} takes no arguments: it fires this schedule "
                      + "once, now. Run it on its own."
                    : BareAction.NotFound(script, [SchedulePath.RunNowFileName]),
                BareAction.NotFoundExit,
                path);
        }

        // Queued for the dispatcher's next tick, which stamps LastRunAt when it actually runs.
        return await RewriteAsync(node, path, existing => Task.FromResult(Rewrite(
            existing with { NextRunAt = timeProvider.GetUtcNow().UtcDateTime },
            Ran($"queued '{existing.Id}' to run now\n", "", 0, path))), ct);
    }

    private static FsResult<FsExecResult> Exec(string stdout, string stderr, int exitCode, string cwd) =>
        new FsResult<FsExecResult>.Ok(Ran(stdout, stderr, exitCode, cwd));

    private static FsExecResult Ran(string stdout, string stderr, int exitCode, string cwd) => new()
    {
        Stdout = stdout, Stderr = stderr, ExitCode = exitCode,
        Truncated = false, TimedOut = false, DurationMs = 0, Cwd = cwd
    };

    internal sealed record SpecDto
    {
        public string? Prompt { get; init; }
        public string? Cron { get; init; }
        public DateTime? RunAt { get; init; }
        public string? UserId { get; init; }
        public IReadOnlyList<string>? DeliverTo { get; init; }
    }

    internal static SpecDto? ParseSpec(string content, out ToolErrorResult? error)
    {
        error = null;
        try
        {
            var spec = JsonSerializer.Deserialize<SpecDto>(content, _parseOptions);
            if (spec is null)
            {
                error = Error(ToolError.Codes.InvalidArgument, "schedule.json is empty");
            }

            return spec;
        }
        catch (JsonException ex)
        {
            error = Error(ToolError.Codes.InvalidArgument, $"Invalid schedule.json: {ex.Message}");
            return null;
        }
    }

    // `keptCron`: the one the schedule already has, which an edit of something else is not refused for.
    private ToolErrorResult? ValidateSpec(SpecDto spec, string? keptCron, TimeZoneInfo zone)
    {
        if (string.IsNullOrWhiteSpace(spec.Prompt))
        {
            return Error(ToolError.Codes.InvalidArgument, "prompt is required");
        }

        if (spec.Cron is null && spec.RunAt is null)
        {
            return Error(ToolError.Codes.InvalidArgument, "Provide either cron or runAt");
        }

        if (spec.Cron is not null && spec.RunAt is not null)
        {
            return Error(ToolError.Codes.InvalidArgument, "Provide only cron OR runAt, not both");
        }

        if (spec.Cron is not null && !cronValidator.IsValid(spec.Cron))
        {
            return Error(ToolError.Codes.InvalidArgument, $"Invalid cron expression: {spec.Cron}");
        }

        if (spec.Cron is not null && spec.Cron != keptCron && ComputeNextRunAt(spec, zone) is null)
        {
            return Error(ToolError.Codes.InvalidArgument, $"cron never runs: no date matches '{spec.Cron}'");
        }

        if (spec.DeliverTo?.Any(string.IsNullOrWhiteSpace) == true)
        {
            return Error(ToolError.Codes.InvalidArgument,
                "deliverTo must be a list of channel ids, e.g. [\"telegram\"] or [\"voice:office-01\"]");
        }

        if (spec.RunAt is { } runAt)
        {
            if (runAt.Kind == DateTimeKind.Unspecified && zone.IsInvalidTime(runAt))
            {
                return Error(ToolError.Codes.InvalidArgument,
                    "runAt falls in a daylight-saving gap (that local time does not exist); pick another time or add an explicit offset");
            }

            if (ToUtc(runAt, zone) <= timeProvider.GetUtcNow().UtcDateTime)
            {
                return Error(ToolError.Codes.InvalidArgument, "runAt must be in the future");
            }
        }

        return null;
    }

    // A bare (zoneless) runAt is wall-clock time in the household's zone; an offset/Z runAt is honored.
    internal static DateTime ToUtc(DateTime runAt, TimeZoneInfo zone) =>
        runAt.Kind == DateTimeKind.Unspecified
            ? TimeZoneInfo.ConvertTimeToUtc(runAt, zone)
            : runAt.ToUniversalTime();

    // Stored times are UTC; render them in the household's zone so the LLM reads local wall-clock.
    private static DateTimeOffset? ToZone(DateTime? utc, TimeZoneInfo zone) =>
        utc is { } u
            ? TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(u, DateTimeKind.Utc)), zone)
            : null;

    // When a written schedule next runs, said by the mount so a reply that states it reads it rather
    // than working out a cron against the turn's timestamp: at 01:09 on a Tuesday, a model told only
    // that a weekday 08:15 schedule was created said its first run was tomorrow. The day is named
    // beside the date, and the wall time carries the zone's name with no offset to apply.
    // Without one it is a cron no date matches, kept from before such a cron was refused.
    private static string NextRun(Schedule schedule, TimeZoneInfo zone) =>
        ToZone(schedule.NextRunAt, zone) is { } next
            ? string.Create(CultureInfo.InvariantCulture,
                $"It next runs on {next:dddd yyyy-MM-dd} at {next:HH:mm}, the household's time ({zone.Id}).")
            : $"It never runs: no date matches its cron '{schedule.CronExpression}'.";

    private DateTime? ComputeNextRunAt(SpecDto spec, TimeZoneInfo zone) =>
        spec.RunAt ?? (spec.Cron is not null
            ? cronValidator.GetNextOccurrence(spec.Cron, timeProvider.GetUtcNow(), zone)
            : null);

    // The files the mount renders rather than stores: the two read-only ones refuse as read-only,
    // the action as executable-only, and anything else is not one of them (null).
    private static FsResult<T>? RefuseFixedFile<T>(ScheduleNodeKind kind, string path) where T : class => kind switch
    {
        ScheduleNodeKind.StatusFile or ScheduleNodeKind.AgentInfoFile => ReadOnly<T>(path),
        ScheduleNodeKind.RunNowFile => ExecutableOnly<T>(path, SchedulePath.RunNowFileName),
        _ => null
    };

    // A write aimed at a path that isn't a writable schedule.json is either one of the rendered
    // files that exists — refused for what it is — or a genuine miss.
    private async Task<FsResult<T>> RejectWriteAsync<T>(ScheduleNode node, string path, CancellationToken ct) where T : class =>
        await NodeExistsAsync(node, ct) && RefuseFixedFile<T>(node.Kind, path) is { } refusal ? refusal : NotFound<T>(path);

    private static ToolErrorResult Error(string code, string message) =>
        new() { ErrorCode = code, Message = message };

    // What the mount is and where its rules are, read every turn; the rules themselves — which agent's
    // directory, the file's fields, cron and runAt in local time, delivery — are the `scheduling`
    // skill's, loaded on the turn that writes one, as the timers mount leaves its own to its skill.
    public const string MountDescription =
        "Scheduled agent tasks, grouped by agent: /schedules/<agentId>/<scheduleId>/schedule.json is one, "
        + "with a read-only status.json beside it and the action ./run_now that fires it at once; "
        + "/schedules/<agentId>/agent_info.json says what that agent does. Which agent's directory to write "
        + "to, the file's fields, timing (always in local time) and delivery are in the `scheduling` skill, not here.";

}
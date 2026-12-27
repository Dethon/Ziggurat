using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Checks;
using McpServerApps.Notifications;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Background;

// A check's two runs of an app's background script: the working tree's, under the tree's manifest, in the
// runner that will run it, so it is shown before it is published or anybody has its notifications on. The
// first run starts from empty state and the second from what the first saved, so a script that tells on its
// first look, or again with no change, shows here. Both read the settings the check starts with
// (AppActions.SettingsFile), so one that waits for its viewer to pick something is seen past that.
//
// - **As the check's person, on its call token**, never an assertion: the agent believes it for a check.
// - Every call is answered as a real run's is (BackgroundCalls). Reads and fetches are real. What it would
//   tell is judged and goes nowhere, and what it remembers is this check's alone, so nothing real is kept,
//   counted or told.
// - **Both hold one turn with the runner**, ahead of the timer's waiting, and wait for the run under way. The
//   wait and the runs end with the check.
//
// Nothing here is an app error: it is in the report, and no person met it.
public sealed class BackgroundChecks(
    BuiltAppStore store, RunnerTurns turns, ScriptRunner runner, BackgroundCalls calls, AppNotifier notifier, AppsSettings settings, TimeProvider clock,
    ILogger<BackgroundChecks> logger)
{
    private static readonly TimeSpan _busy = TimeSpan.FromSeconds(1);

    // How often a run is asked for that no process could be started for. The runner tries for seconds each time.
    private const int StartTries = 3;

    // Null where the app has no script. `stopped` is the check's end.
    public async Task<CheckScript?> RunAsync(BuiltApp app, CheckRequest request, CancellationToken stopped)
    {
        if (request.Manifest.Background is not { Script: var path })
        {
            return null;
        }

        if (settings.Background.Runner.Length == 0)
        {
            return new CheckScript { Script = path, Error = "this deployment has no apps runner, so the script could not be run" };
        }

        try
        {
            var tree = new WorkingTreeFiles(request.Manifest, store.Repository(app));
            var limit = settings.Background.MaxScriptBytes;
            return AppBackground.ReadScript(path, await tree.RepositoryFileAsync(path, limit + 1, stopped), limit) switch
            {
                AppScriptRead.Read { Text: var script } => await RunTwiceAsync(app, request, tree, path, script, stopped),
                AppScriptRead.Refused { Problem: var problem } => new CheckScript { Script = path, Error = problem },
                var other => throw new InvalidOperationException($"A script is read or refused: {other}.")
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stopped.IsCancellationRequested)
        {
            logger.LogError("A check of app {App} could not run its background script: {Failure}", app.Id, ex.GetType().Name);
            return new CheckScript { Script = path, Error = "the server failed to run the script" };
        }
        catch (OperationCanceledException)
        {
            return new CheckScript { Script = path, Error = "the check was over before the script was read" };
        }
    }

    private async Task<CheckScript> RunTwiceAsync(
        BuiltApp app, CheckRequest request, ServedFiles tree, string path, string script, CancellationToken stopped)
    {
        var asked = clock.GetTimestamp();
        IDisposable? turn = null;
        try
        {
            turn = await turns.ForACheckAsync(stopped);
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested)
        {
            // Over while it waited: both runs say they never started.
        }

        using (turn)
        {
            var waited = clock.GetElapsedTime(asked);
            var told = 0;
            ScriptCaller caller(ScriptState state, List<AppNotificationEntry> notifications) =>
                new(app, app.Author, tree, new ViewerProof.CheckCall(request.CallToken, request.Household))
                {
                    State = state,
                    Settings = _ => Task.FromResult(request.Settings),
                    Notify = (notification, _) => Task.FromResult(Mocked(notification, notifications, ref told))
                };

            var first = await RunAsync(null, CheckScriptRun.Empty, caller, path, script, stopped);
            var (state, from) = first.Run.Passed ? (first.Saved, CheckScriptRun.Saved) : (null, CheckScriptRun.Empty);
            var second = await RunAsync(state, from, caller, path, script, stopped);
            return new CheckScript
            {
                Script = path, Waited = waited, Limit = settings.Background.Deadline, Runs = [first.Run, second.Run]
            };
        }
    }

    private async Task<(CheckScriptRun Run, string? Saved)> RunAsync(
        string? starting, string from, Func<ScriptState, List<AppNotificationEntry>, ScriptCaller> callerOf, string path, string script,
        CancellationToken stopped)
    {
        var record = new ScriptRecord();
        var notifications = new List<AppNotificationEntry>();
        var state = new ScriptState(_ => Task.FromResult(starting));
        var caller = callerOf(state, notifications);
        var ended = CheckScriptRun.NeverStarted;
        ScriptEnd? end = null;
        try
        {
            stopped.ThrowIfCancellationRequested();
            ended = CheckScriptRun.CutShort;
            // None of the script ran in either, and neither is its doing: busy with one the runner is still ending,
            // which it was cut off from, or with a machine too loaded to start a process in time.
            var unstarted = 0;
            do
            {
                if (end?.Outcome == ScriptEnd.Busy)
                {
                    await Task.Delay(_busy, clock, stopped);
                }

                end = await runner.RunAsync(
                    ScriptLibrary.With(script), (name, args, running) => calls.AnswerAsync(caller, name, args, running), stopped, record);
            }
            while (end.Outcome == ScriptEnd.Busy || (end.Outcome == ScriptEnd.Unstarted && ++unstarted < StartTries));

            ended = end.Outcome;
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested)
        {
            ended = end?.Outcome == ScriptEnd.Busy ? CheckScriptRun.NeverStarted : ended;
        }

        lock (notifications)
        {
            return (new CheckScriptRun
            {
                From = from,
                Ended = ended,
                Took = end?.Took,
                WaitingOn = ended == ScriptEnd.Deadline ? end!.Waiting : null,
                Warning = ended == ScriptEnd.Done && end!.Took is { } took && CheckScriptRun.IsClose(took, settings.Background.Deadline)
                    ? $"it took {CheckScriptRun.Seconds(took)}, close to the {CheckScriptRun.Seconds(settings.Background.Deadline)} a run has, and is ended past that"
                    : null,
                Error = end?.Error is { } error
                    ? new CheckScriptError(error.Name, Clip(error.Message, AppErrorReport.MaxMessage)!,
                        ScriptStack.Places(error.Stack, path, script).FirstOrDefault()?.ToString(),
                        Clip(ScriptStack.Readable(error.Stack, path, script), AppErrorReport.MaxStack))
                    : null,
                Console = ConsoleEntry.Kept(record.Console.Select(line => new ConsoleEntry(line.Level, line.Text, null)), ScriptRecord.MaxEntries),
                RefusedCalls = record.Refused,
                Notifications = [.. notifications]
            }, state.Set ?? starting);
        }
    }

    // Judged as a real one is, against this check's own count in place of the day's, and told to nobody.
    private ScriptAnswer Mocked(AppNotification notification, List<AppNotificationEntry> notifications, ref int told)
    {
        if (!notifier.Available)
        {
            return new ScriptAnswer.Refused(AppNotifications.Unavailable);
        }

        var limit = settings.Notifications.PerViewerPerDay;
        if (Interlocked.Increment(ref told) > limit)
        {
            return new ScriptAnswer.Refused(AppNotifications.Capped(limit, clock.GetUtcNow() + TimeSpan.FromDays(1)));
        }

        lock (notifications)
        {
            notifications.Add(new AppNotificationEntry
            {
                Operation = AppNotifications.Operations.Notify, Title = notification.Title, Body = notification.Body,
                Path = notification.Path, Tag = notification.Tag, Mocked = true
            });
        }

        return new ScriptAnswer.Value(new JsonObject { ["devices"] = 1, [WriteMock.MockedField] = true });
    }

    private static string? Clip(string? text, int length) => text?.Length > length ? text[..length] : text;
}

// A check's runs of the app's background script, or why there was none (Error).
public sealed record CheckScript
{
    public required string Script { get; init; }

    public string? Error { get; init; }

    // How long they waited for the runner, which may have been running somebody else's.
    public TimeSpan? Waited { get; init; }

    // How long a run may take.
    public TimeSpan? Limit { get; init; }

    public IReadOnlyList<CheckScriptRun> Runs { get; init; } = [];

    [JsonIgnore]
    public bool Passed => Error is null && Runs.All(run => run.Passed);
}

public sealed record CheckScriptRun
{
    internal const string Empty = "empty state";
    internal const string Saved = "what run 1 saved";

    // This server's words, beside the runner's own (ScriptEnd), for a run the check's end came to first.
    internal const string CutShort = "cut short";
    internal const string NeverStarted = "never started";

    // What it started from: empty state for the second too, where the first did not end as it should.
    public required string From { get; init; }

    public required string Ended { get; init; }

    // How long the script ran, its waits included and its process's start not. None where none of it ran.
    public TimeSpan? Took { get; init; }

    // A run that ended well, and close to its limit: it passes here, and may not where what it asks is slower.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Warning { get; init; }

    // The calls a run out of time was waiting on, so what is slow is looked for where it is.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WaitingOn { get; init; }

    public CheckScriptError? Error { get; init; }

    public required IReadOnlyList<ConsoleEntry> Console { get; init; }

    // Calls refused with the tools' envelope: the script's to handle, so not a failure.
    public required IReadOnlyList<RefusedCall> RefusedCalls { get; init; }

    public required IReadOnlyList<AppNotificationEntry> Notifications { get; init; }

    [JsonIgnore]
    public bool Passed => Ended == ScriptEnd.Done;

    // From four fifths of its limit.
    internal static bool IsClose(TimeSpan took, TimeSpan limit) => took >= limit * 0.8;

    internal static string Seconds(TimeSpan time) => string.Create(CultureInfo.InvariantCulture, $"{time.TotalSeconds:0.##} s");
}

// What a run threw, where in the script, and its stack in the script's own lines.
public sealed record CheckScriptError(string Name, string Message, string? At, string? Stack);
using System.Text;
using Infrastructure.Agents.ChatClients;

namespace Tests.Eval.Harness;

// One self-contained file per failed run, in an output directory git ignores. Everything in it is
// something that is gone once the process ends and irrecoverable by re-running, because the next
// run of the same scenario against the same model is a different run.
public static class FailureDump
{
    // At the repository root rather than under bin: a dump is read by a person after the run, and
    // one that a rebuild deletes is one nobody gets to read. Git ignores the directory.
    public static string DefaultDirectory =>
        Path.Combine(RepositoryRoot.Path, ".eval-output");

    // Null when there is nothing to explain, and null again when the scenario passed its k of N:
    // a pass must not carry a failure message. But the run that failed inside a pass is as
    // irrecoverable as any other, so it is kept under flakes/ — a chronic two-of-three is
    // diagnosed from those instead of from another armed run.
    public static string? Describe(string directory, FailedRun run, bool passed = false)
    {
        if (run.Failures.Count == 0)
        {
            return null;
        }

        if (passed)
        {
            Write(Path.Combine(directory, "flakes"), run);
            return null;
        }

        var path = Write(directory, run);

        return $"""
                Scenario '{run.Scenario.Name}' failed ({run.Kind?.Spelled() ?? "rule ignored"}):
                  {string.Join("\n  ", run.Failures)}

                Full dump:
                  {path}
                """;
    }

    // Every failed run of one scenario, in the order they were taken, and each gets its file: a
    // scenario that failed three times has three runs nobody can take again, and the second need
    // not have failed the way the first did. The message stays the first's, so "the first failure"
    // names the same run every time.
    public static string? Describe(string directory, IReadOnlyList<FailedRun> runs, bool passed = false) =>
        runs.Select(run => Describe(directory, run, passed)).ToList().FirstOrDefault();

    public static string Write(string directory, FailedRun run)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Slug(run.Scenario.Name)}-{Guid.NewGuid():N}.md");
        var sent = run.Recording.Requests.Sent;
        File.WriteAllText(path, Render(run) + Requests(Path.GetFileNameWithoutExtension(path) + RequestLog.Extension, sent));
        if (sent.Count > 0)
        {
            run.Recording.Requests.WriteTo(Path.ChangeExtension(path, RequestLog.Extension));
        }

        return path;
    }

    // The requests as sent are in a file of their own: this says which is which, for a wording to be tried on the
    // one that went wrong (Tests/Eval/Replay).
    private static string Requests(string file, IReadOnlyList<string> sent) =>
        sent.Count == 0
            ? ""
            : $"\n## Model requests\n\nAs sent, in {file}, each by what it ended with:\n\n{string.Join('\n', sent.Select((end, index) => $"- {index}: {end}"))}\n";

    private static string Render(FailedRun run)
    {
        var (scenario, recording, decoratedTurn, route, failures, kind) = run;
        var dump = new StringBuilder()
            .AppendLine($"# {scenario.Name}")
            .AppendLine()
            .AppendLine($"Agent: {scenario.AgentId}")
            .AppendLine($"Pinned instant: {scenario.Instant:O}")
            .AppendLine($"Claims: {string.Join(", ", scenario.Claims)}")
            // Beside the recording it is read from: whether the skill was ever loaded decides
            // which half of it the reader goes on to edit.
            .AppendLine($"Failure kind: {kind?.Spelled() ?? "rule ignored"}")
            .AppendLine()
            // The configured model is in the system prompt section below; what a routing surprise
            // is diagnosed from is the one that actually answered.
            .AppendLine($"Served model: {route?.Model ?? "unknown"}")
            .AppendLine($"Served provider: {route?.Provider ?? "unknown"}")
            .AppendLine()
            .AppendLine("## Failed assertions")
            .AppendLine()
            .AppendJoin("\n", failures.Select(f => $"- {f}"))
            .AppendLine()
            .AppendLine()
            .AppendLine("## Decorated turn")
            .AppendLine()
            .AppendLine("```")
            .AppendLine(decoratedTurn)
            .AppendLine("```")
            .AppendLine()
            .AppendLine("## Recorded calls")
            .AppendLine();

        if (recording.Calls.Count == 0)
        {
            dump.AppendLine("None.").AppendLine();
        }

        // A preload sits where it sat: below zero, before the model's first call, and named as
        // the host's so a wrong body in the conversation is read as the judge's and not the model's.
        recording.Calls
            .Select(call => $"""
                             ### {call.Sequence}. {call.ToolName} ({call.Outcome}){(recording.IsPreload(call) ? " — preloaded by the host, before the model's first call" : "")}

                             Arguments:

                             ```json
                             {call.Arguments}
                             ```

                             Result:

                             ```
                             {call.Error ?? call.Result ?? "none"}
                             ```

                             """)
            .ToList()
            .ForEach(section => dump.AppendLine(section));

        var moved = recording.Moved
            .Select(entry =>
                $"- {entry.Key}: " +
                $"{recording.StateBefore.GetValueOrDefault(entry.Key) ?? "absent"} → {entry.Value}")
            .ToList();

        // Only what moved. A dump listing every entity in the home would bury the one line that
        // says the scene the model ran turned three other things off.
        if (recording.StateBefore.Count > 0)
        {
            dump.AppendLine("## What moved in the home")
                .AppendLine()
                .AppendJoin("\n", moved.Count > 0 ? moved : ["- nothing"])
                .AppendLine()
                .AppendLine();
        }

        if (recording.Delegations.Count > 0)
        {
            dump.AppendLine("## Delegated")
                .AppendLine()
                .AppendJoin("\n", recording.Delegations.Select(d => d.Answer is null
                    ? $"- {d.ProfileId}: \"{d.Prompt}\""
                    : $"- {d.ProfileId}: \"{d.Prompt}\"\n\n  Answered:\n\n  ```\n  {d.Answer}\n  ```"))
                .AppendLine()
                .AppendLine();
        }

        // Only a run with real workers has any: what each did with what it was handed, which is
        // where a delegated answer that came back wrong is explained.
        if (recording.WorkerCalls.Count > 0)
        {
            dump.AppendLine("## Worker calls")
                .AppendLine()
                .AppendJoin("\n", recording.WorkerCalls.Select(call =>
                    $"- {call.ToolName} ({call.Outcome}) `{call.Arguments}` → " +
                    $"{Brief(call.Error ?? call.Result ?? "none")}"))
                .AppendLine()
                .AppendLine();
        }

        return dump
            .AppendLine("## Final reply")
            .AppendLine()
            .AppendLine("```")
            .AppendLine(recording.Reply)
            .AppendLine("```")
            .AppendLine()
            .AppendLine("## Assembled system prompt")
            .AppendLine()
            .AppendLine("```")
            .AppendLine(recording.SystemPrompt ?? "(none captured)")
            .AppendLine("```")
            .ToString();
    }

    internal static string Slug(string name) =>
        string.Join("-", name.ToLowerInvariant().Split(
            [' ', '/', '\\', ':'], StringSplitOptions.RemoveEmptyEntries));

    // A worker's page read is the whole page, and the dump is about the parent's run: enough of
    // each result to see what came back, never all of it.
    private const int WorkerResultCap = 600;

    private static string Brief(string text) =>
        (text.Length <= WorkerResultCap ? text : text[..WorkerResultCap] + "…(truncated)")
        .ReplaceLineEndings(" ");
}

// One failed run, whole. The route is carried beside the recording rather than read off it: under
// k of N the provider name is resolved after the fact, and the run being explained is the one that
// failed rather than the last one taken.
public sealed record FailedRun(
    Scenario Scenario,
    Recording Recording,
    string DecoratedTurn,
    ServedRoute? Route,
    IReadOnlyList<string> Failures,
    FailureKind? Kind = null);
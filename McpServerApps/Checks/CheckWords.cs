using Domain.Apps;
using Domain.Tools.FileSystem;
using McpServerApps.Background;
using McpServerApps.Store;
using McpServerApps.Vfs;

namespace McpServerApps.Checks;

// What a check's report comes to in the few lines its command answers: counts first, then what went wrong.
internal static class CheckWords
{
    // Counts per viewport, then what went wrong, so a fix needs no read of the report: a viewport that saw
    // exactly what one before it saw names that one instead of saying it all again.
    public static string Summary(BuiltApp app, CheckReport report, int assertions)
    {
        var detailed = new List<(string Viewport, IReadOnlyList<string> Lines)>();
        var lines = report.Viewports.SelectMany(v =>
        {
            var counts = $"- {v.Name}: {v.Console.Count(c => c.Type is ConsoleEntry.Error or ConsoleEntry.Uncaught)} console errors, {v.FailedRequests.Count} failed requests, "
                         + $"{v.PolicyViolations.Count} policy violations, {v.RefusedReads.Count} refused reads, "
                         + $"{v.FailedAsks.Count} failed asks, {v.Writes.Count(w => w.ErrorCode is null)} mocked and "
                         + $"{v.Writes.Count(w => w.ErrorCode is not null)} refused writes, "
                         + $"{v.AskWrites.Sum(a => a.Writes.Count)} mocked by asks, "
                         + $"{v.Notifications.Count(n => n.ErrorCode is null)} mocked and "
                         + $"{v.Notifications.Count(n => n.ErrorCode is not null)} refused notifications, assertions "
                         + $"{v.Assertions.Count(a => a.Passed)} passed and {v.Assertions.Count(a => !a.Passed)} failed"
                         + (v.Settled ? "" : " (the page never went quiet)")
                         + (v.Finished || !report.DeadlineHit ? "" : $" (cut short at the deadline: {Unrun(v, assertions)})");
            var details = Details(v, new Uri(report.Origin).Host);
            var same = details.Count == 0 ? null : detailed.FirstOrDefault(d => d.Lines.SequenceEqual(details)).Viewport;
            detailed.Add((v.Name, details));
            IEnumerable<string> seen = same is not null ? [$"  the same as {same}"] : details;
            return seen.Prepend(counts).Concat(Slowest(v, report.Parallel));
        }).ToList();
        var waited = report.StartedAt - report.AskedAt;
        var waitedFor = waited >= TimeSpan.FromSeconds(1) ? $"waited {waited.TotalSeconds:0} s for another check to finish; " : "";
        var stopped = report.DeadlineHit ? $"stopped at its deadline of {Spoken(report.Deadline)}; " : "";
        // From the ask, as the deadline counts: how near the check came to it.
        var took = report.DeadlineHit ? "" : $" in {Spoken(report.FinishedAt - report.AskedAt)} of its {Spoken(report.Deadline)}";
        lines.AddRange(report.Background is { } script ? ScriptSummary(script) : []);
        var cut = report.DeadlineHit ? lines.Concat(Cut(report)).ToList() : lines;
        return $"checked the preview of {app.Slug} at {report.Path}{took}: {waitedFor}{stopped}\n{string.Join("\n", cut)}\n"
               + $"screenshots{(report.Parallel is null ? " (each viewport's -after.png once its assertions ran)" : "")}, the home-screen icon as it installs ({string.Join(", ", AppChecks.IconSizes.Select(AppChecks.IconFile))}) and "
               + $"{AppChecks.ReportFile} are in /{app.Slug}/{AppsFileSystem.ChecksOutput}/{AppChecks.LatestDirectory}/ (file_read shows a picture)\n";
    }

    // Each of the background script's runs as a viewport is: how it went, then what went wrong.
    private static IEnumerable<string> ScriptSummary(CheckScript script)
    {
        if (script.Error is { } why)
        {
            yield return $"- {script.Script} was not run: {why}";
        }

        if (script.Waited is { } waited && waited >= TimeSpan.FromSeconds(1))
        {
            yield return $"- {script.Script} waited {waited.TotalSeconds:0} s for the apps runner, which runs one script at a time";
        }

        foreach (var line in script.Runs.SelectMany((run, i) => Summarised(script, run, i + 1)))
        {
            yield return line;
        }
    }

    private static IEnumerable<string> Summarised(CheckScript script, CheckScriptRun run, int number)
    {
        var afresh = number > 1 && run.From == CheckScriptRun.Empty ? ", since run 1 did not end as it should" : "";
        IEnumerable<string> threw = run.Error is { } error
            ? [$"threw: {error.Name}: {error.Message.Split('\n')[0]}{(error.At is { } at ? $" ({at})" : "")}"]
            : [];
        IEnumerable<string> outOfTime = run.WaitingOn is { } waitingOn
            ? [$"failed: it ran out of the {CheckScriptRun.Seconds(script.Limit!.Value)} a run has, waiting on {(waitingOn.Count == 0 ? "no call" : string.Join(", ", waitingOn))}"]
            : [];
        IEnumerable<string> close = run.Warning is { } warning ? [$"warning: {warning}"] : [];
        var took = run.Took is { } time ? $" in {CheckScriptRun.Seconds(time)} of its {CheckScriptRun.Seconds(script.Limit!.Value)}" : "";
        return Detailed(outOfTime.Concat(close).Concat(threw)
                .Concat(run.RefusedCalls.Select(call => $"refused call: {call.Call}: {call.ErrorCode}: {call.Message}"))
                .Concat(run.Notifications.Select(Told)))
            .Prepend($"- {script.Script}, run {number} (from {run.From}{afresh}): {run.Ended}{took}, {Count(run.Console.Count, "console line")}, "
                     + $"{Count(run.RefusedCalls.Count, "refused call")}, {Count(run.Notifications.Count, "mocked notification")}");
    }

    private static string Told(AppNotificationEntry notification) => "mocked notification: "
        + (notification.Title is not { } title ? notification.Operation
            : notification.Body is { Length: > 0 } body ? $"{title}: {body}"
            : title);

    // What the deadline left undone, and how to fit a check inside it.
    private static IEnumerable<string> Cut(CheckReport report)
    {
        if (report.Unopened.Count > 0)
        {
            yield return $"- never opened: {string.Join(", ", report.Unopened)}";
        }

        if (!report.IconShown)
        {
            yield return "- the home-screen icon was not drawn";
        }

        yield return "  to fit: run what is left with --failed, check one --viewport at a time, several files at once with --parallel, or make the slowest assertions quicker";
    }

    private static string Unrun(ViewportReport viewport, int assertions) =>
        viewport.Screenshot is null ? "before its screenshot"
            : $"{viewport.Assertions.Count} of {assertions} assertions ran"
              + string.Concat(viewport.Running.Select(cut => $", {cut.File} still running after {CheckScriptRun.Seconds(cut.Took)}"));

    private const int SlowestNamed = 5;
    private static readonly TimeSpan _longAssertions = TimeSpan.FromSeconds(30);

    // Which assertions to make quicker, where a viewport's took long together. Run at once (`--parallel`) their
    // times add up past what the check took, which is said as such, not read as a check past its deadline.
    private static IEnumerable<string> Slowest(ViewportReport viewport, int? parallel)
    {
        var took = viewport.Assertions.Aggregate(TimeSpan.Zero, (sum, a) => sum + a.Took);
        if (took >= _longAssertions)
        {
            var slowest = viewport.Assertions.OrderByDescending(a => a.Took).Take(SlowestNamed);
            var together = parallel is { } pages ? $" together, up to {pages} at a time" : "";
            yield return $"  assertions took {took.TotalSeconds:0} s{together}, the slowest: "
                         + string.Join(", ", slowest.Select(a => $"{a.File} {CheckScriptRun.Seconds(a.Took)}"));
        }
    }

    private static string Spoken(TimeSpan span) =>
        span < TimeSpan.FromMinutes(1) || span.Seconds != 0 ? $"{span.TotalSeconds:0} s" : $"{span.TotalMinutes:0} min";

    private const int MaxDetailLines = 12;
    private const int MaxDetailLength = 240;

    private static IReadOnlyList<string> Details(ViewportReport v, string preview)
    {
        IEnumerable<string> unseen = v.Error is { } left ? [$"failed: {left}"] : [];
        var all = unseen.Concat(v.Assertions.Where(a => !a.Passed).Select(a => $"failed: {a.File}: {a.Message}"))
            .Concat(v.Console.Where(c => c.Type is ConsoleEntry.Error or ConsoleEntry.Uncaught)
                .Select(c => c.Type == ConsoleEntry.Uncaught ? $"uncaught: {c.Text}" : $"console error{Where(c.Location, preview)}: {c.Text}"))
            .Concat(v.FailedRequests.Select(r => $"failed request: {r.Method} {r.Url}: {(r.Status is { } status ? status : r.Error)}"))
            .Concat(v.PolicyViolations.Select(p => $"policy violation: {p.Directive} {p.BlockedUri ?? p.SourceFile ?? "inline"}"))
            .Concat(v.RefusedReads.Select(r => $"refused read: {r.Operation} {r.Path}: {r.ErrorCode ?? "unknown"}"
                                               + (r.Message is { } why ? $": {why}" : "")))
            .Concat(v.FailedAsks.Select(a => $"failed ask: {a.ErrorCode}" + (a.Message is { } why ? $": {why}" : "")
                                             + (a.Failure is { } said ? $" (the agent said: {said})" : "")
                                             + (a.Reply is { } reply ? $" (its reply: {reply})" : "")))
            .Concat(v.Writes.Where(w => w.ErrorCode is not null).Select(w => $"refused write: {w.ErrorCode}: {w.Message}"))
            .Concat(v.Notifications.Where(n => n.ErrorCode is not null).Select(n => $"refused notification: {n.ErrorCode}: {n.Message}"))
            // Last, so the cap cuts what a press would have written before anything that went wrong.
            .Concat(v.Writes.Where(w => w.ErrorCode is null).Select(w => $"{(w.Mocked == true ? "mocked write" : "write")}: "
                                                                          + string.Join(' ', Written(w))))
            // An ask's in the same shape, saying which ask made it.
            .Concat(v.AskWrites.SelectMany(a => a.Writes.Select(w => $"mocked write: {string.Join(' ', Written(w))}"
                                                                      + (a.Text is { } asked ? $" (by the ask: {asked})" : " (by an ask)"))))
            .Concat(v.Notifications.Where(n => n.ErrorCode is null).Select(Told));
        return Detailed(all);
    }

    private static IReadOnlyList<string> Detailed(IEnumerable<string> details)
    {
        var all = details.Select(line => $"  {Clip(line)}").ToList();
        return all.Count <= MaxDetailLines
            ? all
            : [.. all.Take(MaxDetailLines), $"  and {all.Count - MaxDetailLines} more in {AppChecks.ReportFile}"];
    }

    // A write as the page asked it: the operation, its path (a move's both ends), a run's words as its line spells
    // them, and how a run ended where it ended badly (a mocked run of an action not there ends 127).
    private static IEnumerable<string> Written(AppWriteEntry write) =>
        new[] { write.Operation, write.Path, write.Destination }.OfType<string>()
            .Concat((write.Args ?? []).Select(BareAction.Quote))
            .Concat(write.ExitCode is { } code and not 0 ? [$"(exit {code})"] : []);

    // Where a console line came from, before its text so clipping keeps it: Chromium's line for a failed
    // load names the address only here. The preview's own addresses by path, a load's ":0:0" dropped.
    private static string Where(string? location, string preview)
    {
        if (string.IsNullOrEmpty(location))
        {
            return "";
        }

        var at = location.EndsWith(":0:0", StringComparison.Ordinal) ? location[..^4] : location;
        return Uri.TryCreate(at, UriKind.Absolute, out var uri) && string.Equals(uri.Host, preview, StringComparison.OrdinalIgnoreCase)
            ? $" at {uri.PathAndQuery}"
            : $" at {at}";
    }

    // One line of a detail: its first line only (an uncaught error's stack stays in the report), clipped.
    private static string Clip(string line)
    {
        var first = line.Split('\n')[0].TrimEnd();
        return first.Length <= MaxDetailLength ? first : $"{first[..MaxDetailLength]}…";
    }

    // What a check that refused its page's calls is for: an error or a rejection the page left unhandled is
    // what a person would have met, so it fails the check, which a household that answers never does for it.
    public static string LeftUncaught(CheckReport report) =>
        report.Refused is null
        || report.Viewports.Select(v => (v.Name, Left: v.Console.Count(c => c.Type == ConsoleEntry.Uncaught))).Where(v => v.Left > 0).ToList()
            is not { Count: > 0 } left
            ? ""
            : $"the page left {Listed([.. left.Select(v => $"{Count(v.Left, "error")} uncaught at {v.Name}")])}: "
              + "catch what a refused call throws and say it in the page\n";

    public static string Listed(IReadOnlyList<string> words) =>
        words.Count < 2 ? string.Concat(words) : $"{string.Join(", ", words.Take(words.Count - 1))} and {words[^1]}";

    public static string Count(int count, string what) => $"{count} {what}{(count == 1 ? "" : "s")}";
}
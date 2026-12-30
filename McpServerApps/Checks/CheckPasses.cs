using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpServerApps.Store;

namespace McpServerApps.Checks;

// How each of an app's assertion files last came out, by viewport, and on which of its code. Two ask:
// `./check --failed`, which leaves out a file that has passed as it is: its last run at a viewport passed with the
// same source, at the same route, from the same settings, whatever else changed in the app (a whole check before
// publishing answers for that); and `./publish`, which says how they stand on the code it serves (StandingAsync).
// A check says nothing of a file it never ran, so after one its deadline cut the next --failed takes the suite up
// where it stopped. Kept beside the working files they ran on (WorkingFiles.PassesFile), rewritten whole by one check at a
// time, since checks of one app may end together.
internal sealed class CheckPasses
{
    // Code: the fingerprint of what it ran on; none where the app was edited under it, which says nothing of either.
    private sealed record Outcome(bool Passed, string? Code);

    private sealed record Ran(string As, string Path, IReadOnlyDictionary<string, Outcome> Viewports);

    // Codes: the newest few that were run on, oldest first, to name what changed since.
    private sealed record Kept(IReadOnlyDictionary<string, Ran> Files, IReadOnlyList<AppCode> Codes)
    {
        public static readonly Kept None = new(new Dictionary<string, Ran>(), []);
    }

    private const int MaxCodes = 4;

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _files = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<CheckAssertion>> NotPassedAsync(WorkingFiles on, CheckRequest request, CancellationToken ct)
    {
        var files = (await ReadAsync(on, ct)).Files;
        return
        [
            .. request.Assertions.Where(assertion =>
                !(files.GetValueOrDefault(assertion.File) is { } ran
                  && ran.As == As(request.Path, request.Settings, assertion)
                  && request.Viewports.All(viewport => ran.Viewports.GetValueOrDefault(viewport.Name) is { Passed: true })))
        ];
    }

    // How those files stand on that code: at the route and the viewports each last ran at, since which to run is
    // the agent's to choose (a file that is not about layout needs no second one).
    public async Task<CheckStanding> StandingAsync(
        WorkingFiles on, IReadOnlyList<CheckAssertion> assertions, string? settings, AppCode code, CancellationToken ct)
    {
        var kept = await ReadAsync(on, ct);
        var ran = assertions.ToLookup(assertion =>
            kept.Files.GetValueOrDefault(assertion.File) is not { } last || last.As != As(last.Path, settings, assertion) ? Stood.NeverRun
            : last.Viewports.Values.Where(outcome => outcome.Code == code.Fingerprint).ToList() is not { Count: > 0 } here ? Stood.Stale
            : here.All(outcome => outcome.Passed) ? Stood.Passed
            : Stood.Failed, assertion => assertion.File);
        var staleOn = ran[Stood.Stale].SelectMany(file => kept.Files[file].Viewports.Values).Select(outcome => outcome.Code).ToHashSet();
        return new CheckStanding
        {
            Passed = [.. ran[Stood.Passed]],
            Failed = [.. ran[Stood.Failed]],
            Stale = [.. ran[Stood.Stale]],
            NeverRun = [.. ran[Stood.NeverRun]],
            ChangedSince = kept.Codes.LastOrDefault(before => staleOn.Contains(before.Fingerprint)) is { } newest
                ? code.ChangedSince(newest)
                : []
        };
    }

    private enum Stood { Passed, Failed, Stale, NeverRun }

    // `code`: what the check ran on from its start to its end, or none where that was not one code.
    public async Task RecordAsync(WorkingFiles on, CheckRequest request, CheckReport report, AppCode? code, CancellationToken ct)
    {
        var outcomes = report.Viewports
            .SelectMany(viewport => viewport.Assertions.Select(outcome => (outcome.File, Viewport: viewport.Name, outcome.Passed)))
            .ToLookup(outcome => outcome.File, StringComparer.Ordinal);
        if (outcomes.Count == 0)
        {
            return;
        }

        var gate = _files.GetOrAdd(on.PassesFile, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var kept = await ReadAsync(on, ct);
            var now = request.Assertions.Where(assertion => outcomes.Contains(assertion.File)).Select(assertion =>
            {
                var identity = As(request.Path, request.Settings, assertion);
                var viewports = kept.Files.GetValueOrDefault(assertion.File) is { } before && before.As == identity
                    ? before.Viewports.ToDictionary(StringComparer.Ordinal)
                    : [];
                foreach (var outcome in outcomes[assertion.File])
                {
                    viewports[outcome.Viewport] = new Outcome(outcome.Passed, code?.Fingerprint);
                }

                return KeyValuePair.Create(assertion.File, new Ran(identity, request.Path, viewports));
            });
            var written = new Kept(
                kept.Files.Where(file => !outcomes.Contains(file.Key)).Concat(now).ToDictionary(StringComparer.Ordinal),
                code is null
                    ? kept.Codes
                    : [.. kept.Codes.Where(before => before.Fingerprint != code.Fingerprint).Append(code).TakeLast(MaxCodes)]);
            var file = on.PassesFile;
            var temp = file + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(written, _json), ct);
            File.Move(temp, file, overwrite: true);
        }
        catch (DirectoryNotFoundException)
        {
            // The app, or this copy of it, was deleted while its check ran: nothing to remember it for.
        }
        finally
        {
            gate.Release();
        }
    }

    // How they came out on files that were just published is how they did on the ones those became.
    public async Task HandOverAsync(WorkingFiles from, WorkingFiles to, CancellationToken ct)
    {
        var gate = _files.GetOrAdd(to.PassesFile, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(from.PassesFile))
            {
                File.Move(from.PassesFile, to.PassesFile, overwrite: true);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // A file kept by an older server, or cut by a crash, is as none: every file runs once more.
    private static async Task<Kept> ReadAsync(WorkingFiles on, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize<Kept>(await File.ReadAllTextAsync(on.PassesFile, ct), _json)
                is { Files: not null, Codes: not null } kept
                ? kept
                : Kept.None;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return Kept.None;
        }
    }

    // What an assertion ran as: its own source, at the route the page opened, from the settings it started with.
    private static string As(string path, string? settings, CheckAssertion assertion) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{path}\n{settings}\n{assertion.Source}")));
}

// How an app's assertion files stand on one version of its code.
public sealed record CheckStanding
{
    public required IReadOnlyList<string> Passed { get; init; }
    public required IReadOnlyList<string> Failed { get; init; }

    // Ran as they are, on other code alone.
    public required IReadOnlyList<string> Stale { get; init; }

    // Not as they are now: written or edited since, or run from other settings.
    public required IReadOnlyList<string> NeverRun { get; init; }

    // The app's files that changed since the newest code a stale one ran on; none where that is no longer known.
    public required IReadOnlyList<string> ChangedSince { get; init; }
}
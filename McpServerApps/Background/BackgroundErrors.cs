using System.Collections.Concurrent;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Metrics;
using Infrastructure.Metrics;
using McpServerApps.Serving;
using McpServerApps.Store;

namespace McpServerApps.Background;

// A background run that failed, kept in the app's errors beside its pages' (AppErrorLog) and told to the
// operator as theirs are, on the same terms: the author's own keeps its words, at the lines of their file;
// another member's keeps how it ended, a standard name, and places this server found in the script it
// served, since every word of a script's error is the script's to write and its author reads this file.
// What it wrote to its console is kept of nobody's.
//
// A script runs every few minutes, so the same failure is kept once a day for each commit and person and
// the rest of what went wrong stays in the file. The same is how it ended, its standard name and the line
// it came from, never its words, which may differ each time. In memory: a restart says each once more.
public sealed class BackgroundErrors(AppErrorLog log, TimeProvider clock, IMetricsPublisher? metrics = null)
{
    private static readonly TimeSpan _once = TimeSpan.FromDays(1);

    // How much of a stack is read, before anything is looked for in it: more than is kept, since putting it
    // in its file's lines shortens it. It may come with a megabyte made slow to search, and every run waits
    // on this one: unbounded, one took most of a minute.
    private const int MaxRead = AppErrorReport.MaxStack * 2;

    private readonly IMetricsPublisher _metrics = metrics ?? NoOpMetricsPublisher.Instance;
    private readonly ConcurrentDictionary<Failure, DateTimeOffset> _kept = new();

    private sealed record Failure(string App, string? Commit, Account Person, string Ended, string? Name, int? Line);

    public async Task RecordAsync(
        BuiltApp app, Account person, string path, string script, ScriptEnd end, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var stack = Clip(end.Error?.Stack, MaxRead);
        var places = ScriptStack.Places(stack, path, script).Take(AppErrorReduction.MaxFrames).ToList();
        var name = end.Error is { Name: var thrown } ? AppErrorReduction.NameOf(thrown) : null;
        var failure = new Failure(app.Id, app.PublishedCommit, person, end.Outcome, name, places.FirstOrDefault()?.Line);
        foreach (var old in _kept.Where(kept => now - kept.Value >= _once))
        {
            _kept.TryRemove(old);
        }

        if (!_kept.TryAdd(failure, now))
        {
            return;
        }

        var entry = new AppErrorEntry
        {
            Time = now,
            Kind = AppErrors.Kinds.Background,
            Viewer = person.UserId,
            Origin = AppErrorEntry.Published,
            Background = new AppErrorBackground { Ended = end.Outcome, Commit = app.PublishedCommit }
        };
        entry = person == app.Author
            ? entry with
            {
                Message = end.Error is { } error ? Clip($"{error.Name}: {error.Message}", AppErrorReport.MaxMessage) : null,
                Stack = Clip(ScriptStack.Readable(stack, path, script), AppErrorReport.MaxStack)
            }
            : entry with
            {
                Name = name,
                Frames = end.Error is null ? null : [.. places.Select(place => place.ToString())],
                Reduced = AppErrorReduction.Note
            };

        await log.RecordAsync(app, entry, ct);
        _metrics.ForHousehold(app.HouseholdId).Publish(new ErrorEvent
        {
            Service = AppErrorReports.ServiceName,
            ErrorType = AppErrors.ErrorType,
            Message = $"{app.Slug}-{app.Id}: {entry.Kind}: {entry.Message ?? entry.Name ?? end.Outcome}"
        });
    }

    private static string? Clip(string? text, int length) => text?.Length > length ? text[..length] : text;
}
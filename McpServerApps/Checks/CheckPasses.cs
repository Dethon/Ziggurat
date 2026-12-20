using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpServerApps.Store;

namespace McpServerApps.Checks;

// Which of an app's assertion files have passed as they are, and at which viewports: what `./check --failed`
// leaves out. A file has passed as it is where its last run at a viewport passed with the same source, at the
// same route, from the same settings. A check says nothing of a file it never ran, so after one its deadline
// cut the next --failed takes the suite up where it stopped. What else changed in the app is not asked: a
// whole check before publishing answers for that. Kept beside the repository (BuiltAppStore.PassesFile),
// rewritten whole by one check at a time, since checks of one app may end together.
internal sealed class CheckPasses(BuiltAppStore store)
{
    private sealed record Pass(string As, IReadOnlyList<string> Viewports);

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _apps = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<CheckAssertion>> NotPassedAsync(BuiltApp app, CheckRequest request, CancellationToken ct)
    {
        var passes = await ReadAsync(app, ct);
        return
        [
            .. request.Assertions.Where(assertion =>
                !(passes.GetValueOrDefault(assertion.File) is { } pass
                  && pass.As == As(request, assertion)
                  && request.Viewports.All(viewport => pass.Viewports.Contains(viewport.Name))))
        ];
    }

    public async Task RecordAsync(BuiltApp app, CheckRequest request, CheckReport report, CancellationToken ct)
    {
        var ran = report.Viewports
            .SelectMany(viewport => viewport.Assertions.Select(outcome => (outcome.File, Viewport: viewport.Name, outcome.Passed)))
            .ToLookup(outcome => outcome.File, StringComparer.Ordinal);
        if (ran.Count == 0)
        {
            return;
        }

        var gate = _apps.GetOrAdd(app.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var passes = await ReadAsync(app, ct);
            var now = request.Assertions.Where(assertion => ran.Contains(assertion.File)).Select(assertion =>
            {
                var identity = As(request, assertion);
                var before = passes.GetValueOrDefault(assertion.File) is { } pass && pass.As == identity ? pass.Viewports : [];
                var outcomes = ran[assertion.File].ToList();
                return KeyValuePair.Create(assertion.File, new Pass(identity,
                [
                    .. before.Except(outcomes.Select(outcome => outcome.Viewport))
                        .Concat(outcomes.Where(outcome => outcome.Passed).Select(outcome => outcome.Viewport))
                        .Distinct().Order(StringComparer.Ordinal)
                ]));
            });
            var file = store.PassesFile(app);
            var temp = file + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(
                passes.Where(pass => !ran.Contains(pass.Key)).Concat(now).ToDictionary(StringComparer.Ordinal), _json), ct);
            File.Move(temp, file, overwrite: true);
        }
        catch (DirectoryNotFoundException)
        {
            // The app was deleted while its check ran: nothing to remember it for.
        }
        finally
        {
            gate.Release();
        }
    }

    // A file kept by an older server, or cut by a crash, is as none: every file runs once more.
    private async Task<IReadOnlyDictionary<string, Pass>> ReadAsync(BuiltApp app, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Pass>>(await File.ReadAllTextAsync(store.PassesFile(app), ct), _json)
                   ?? [];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return new Dictionary<string, Pass>();
        }
    }

    // What an assertion ran as: its own source, at the route the page opened, from the settings it started with.
    private static string As(CheckRequest request, CheckAssertion assertion) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{request.Path}\n{request.Settings}\n{assertion.Source}")));
}
using System.Text.Json;
using McpServerApps.Serving;
using Microsoft.Playwright;

namespace McpServerApps.Checks;

// `--parallel`: each assertion in a fresh page of its own, so none depends on what another left, and as many at once
// as asked within Checks:ParallelPages over the whole server.
public sealed partial class AppChecks
{
    private readonly SemaphoreSlim _parallelPages = new(settings.Checks.ParallelPages);

    public int MaxParallel => settings.Checks.MaxParallel;

    private Task AssertApartAsync(
        IBrowser browser, ViewportRun seen, Preview preview, CheckRequest request, Func<CheckRecord, string> openSession, CancellationToken stopped) =>
        Parallel.ForEachAsync(
            request.Assertions.Index(),
            new ParallelOptions { MaxDegreeOfParallelism = request.Parallel!.Value, CancellationToken = stopped },
            async (assertion, _) =>
            {
                await _parallelPages.WaitAsync(stopped);
                try
                {
                    // A record and a session of its own: a record keeps what arrives under the one page open now.
                    var record = new CheckRecord(request.Settings, request.Refuse);
                    var page = seen.Apart[assertion.Index] = new ViewportRun(seen.Viewport, record.Begin(), preview.Origin);
                    var session = openSession(record);
                    try
                    {
                        await using var opened = await OpenAsync(browser, page, preview, session, stopped);
                        await AssertAsync(opened, page, assertion.Item, stopped);
                        Finish(opened, page);
                    }
                    finally
                    {
                        sessions.End(session);
                    }

                    await record.SettledAsync().WaitAsync(stopped);
                }
                finally
                {
                    _parallelPages.Release();
                }
            });

    // The viewport's own page, which only loaded, and each assertion's: what loading alone does is said once, then
    // what each page did beyond it, in the files' order.
    private static ViewportReport Together(ViewportReport loaded, IReadOnlyList<ViewportReport?> apart)
    {
        var pages = apart.OfType<ViewportReport>().ToList();
        return loaded with
        {
            Finished = loaded.Finished && apart.All(page => page is { Finished: true }),
            Error = loaded.Error ?? pages.Select(page => page.Error).FirstOrDefault(error => error is not null),
            Console = ConsoleEntry.Kept(everyOne(page => page.Console), MaxEntries),
            FailedRequests = all(page => page.FailedRequests),
            PolicyViolations = all(page => page.PolicyViolations),
            RefusedReads = all(page => page.RefusedReads),
            FailedAsks = all(page => page.FailedAsks),
            Writes = all(page => page.Writes),
            AskWrites = all(page => page.AskWrites),
            Notifications = all(page => page.Notifications),
            Assertions = [.. pages.SelectMany(page => page.Assertions)],
            Running = [.. pages.SelectMany(page => page.Running)]
        };

        IReadOnlyList<T> all<T>(Func<ViewportReport, IReadOnlyList<T>> of) => [.. everyOne(of).Take(MaxEntries)];

        IEnumerable<T> everyOne<T>(Func<ViewportReport, IReadOnlyList<T>> of) =>
            of(loaded).Concat(pages.SelectMany(page => Beyond(of(page), of(loaded))));
    }

    // Compared as the report writes them: an entry's lists are equal by what they hold.
    private static IEnumerable<T> Beyond<T>(IReadOnlyList<T> entries, IReadOnlyList<T> loading)
    {
        var known = loading.Select(entry => JsonSerializer.Serialize(entry, _json)).ToList();
        return entries.Where(entry => !known.Remove(JsonSerializer.Serialize(entry, _json)));
    }
}
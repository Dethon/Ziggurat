using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Waiting for a page to stop changing, or to finish leaving for the document its own script sent it to.
public partial class PlaywrightWebBrowser
{
    private static async Task ScrollToLoadAsync(IPage page, int scrollSteps, CancellationToken ct)
    {
        for (var i = 1; i <= scrollSteps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await page.EvaluateAsync($"() => window.scrollTo(0, document.body.scrollHeight * {i} / {scrollSteps})");
            await Task.Delay(200, ct);
        }

        await page.EvaluateAsync("() => window.scrollTo(0, 0)");
    }

    // Ramped, so a settled page waits less than one still rendering. Capped at 1200 ms on purpose: a longer
    // tail cost 2.4 s on pages that never settle (elmundo.es, github.com), whose churn is ads and carousels.
    private static readonly int[] _stabilityIntervalsMs = [100, 300, 400, 400];

    // Element count plus text length, not the serialized document: ~20 bytes a check instead of up to 2 MB
    // (824 ms of transfer on a 1.8 MB page), and it tracks what is extracted, so a spinner's inline style no
    // longer counts as rendering. documentElement, not body: body is null on XML and frameset documents, and
    // the throw would turn a working browse into an error.
    private const string DomFingerprintScript =
        """
        () => {
            const root = document.documentElement;
            if (!root) return '0:0';
            return root.getElementsByTagName('*').length + ':' + (root.textContent || '').length;
        }
        """;

    // Catches client-side rendering after DOMContentLoaded. The sleeps are the only real cost, so the baseline
    // reading is taken at once.
    internal static async Task WaitForDomStabilityAsync(
        IPage page,
        CancellationToken ct = default,
        int stableCountRequired = 2,
        IReadOnlyList<int>? intervalsMs = null)
    {
        var intervals = intervalsMs ?? _stabilityIntervalsMs;
        var previousHtml = await ReadFingerprintAsync(page);
        var stableCount = 0;

        foreach (var interval in intervals)
        {
            ct.ThrowIfCancellationRequested();

            await Task.Delay(interval, ct);
            var currentHtml = await ReadFingerprintAsync(page);

            if (currentHtml is not null && currentHtml == previousHtml)
            {
                stableCount++;
                if (stableCount >= stableCountRequired)
                {
                    return;
                }
            }
            else
            {
                stableCount = 0;
            }

            previousHtml = currentHtml;
        }
    }

    // Null when the page navigated during the reading: a change like any other, not a failed browse. A closed
    // page or a dead connection still throws: no later reading can answer that.
    private static async Task<string?> ReadFingerprintAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string>(DomFingerprintScript);
        }
        catch (PlaywrightException ex) when (!IsConnectionClosed(ex))
        {
            return null;
        }
    }

    // Marks a document once its own script starts a navigation to another: the Navigation API's navigate
    // event, else beforeunload. Read by IsLeavingAsync; the next document starts unmarked.
    internal const string LeavingMark = """
        (() => {
          const mark = () => { document.__zigguratLeaving = true; };
          if (window.navigation) {
            window.navigation.addEventListener('navigate', e => { if (!e.destination.sameDocument) mark(); });
          } else {
            window.addEventListener('beforeunload', mark);
          }
        })();
        """;

    // A request the watch saw, or a page saying it is leaving before its request was seen, which the watch is
    // then told to wait out to the next commit. A page that cannot be asked is left to the watch.
    private static async Task<bool> IsLeavingAsync(IPage page, MainFrameNavigationWatch watch)
    {
        if (watch.InFlight)
        {
            return true;
        }

        try
        {
            if (!await page.EvaluateAsync<bool>("() => !!document.__zigguratLeaving"))
            {
                return false;
            }
        }
        catch (PlaywrightException)
        {
            return false;
        }

        watch.ExpectNextCommit();
        return true;
    }

    // The first document's readiness, for one the page navigated to.
    private static async Task WaitForReadyStateAsync(IPage page)
    {
        try
        {
            await page.WaitForFunctionAsync(
                "() => document.readyState === 'interactive' || document.readyState === 'complete'",
                null,
                new() { Timeout = (float)_selfNavigationDeadline.TotalMilliseconds });
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is PlaywrightException && !IsConnectionClosed(ex)))
        {
            // Read as it stands: the stability wait after this one still runs.
        }
    }
}
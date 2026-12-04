using System.Diagnostics;
using Domain.Contracts;
using Domain.Judgments;
using Domain.Tools.Web;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Closes the overlays a page puts between the browser and its content, in three steps that each cost more
// than the last and run only when the one before came up empty: a selector, a word in a control's name, and,
// for an overlay both left standing, a judgment over its controls (ModalJudge; without one, no third step).
//
// The container selectors overlap: a `modal cookie-banner` is a cookie wall and a newsletter to the scan, so
// two kinds can be one wall. Every step tries the kinds one at a time and, after a dismissal, rescans and
// drops a kind whose overlay is gone: it was the wall just closed, counted once under the kind that closed it.
//
// Every pass is traced at Debug (the kinds found; per control why it was passed over or how its click
// failed): a wall left standing says nothing of which it was.
//   ModalDismisser.cs             the polling window and the order of the three steps
//   ModalDismisser.Patterns.cs    the default patterns and their text regexes
//   ModalDismisser.CheapPaths.cs  the selector and word steps
//   ModalDismisser.Judgment.cs    listing an overlay's controls for the judge and clicking its pick
//   ModalDismisser.Page.cs        in-page scans and probes, and the click that must not leave the page
//   ModalPageScripts.cs           the page functions the scan, the probes and the judge's listing share
public partial class ModalDismisser(ModalJudge? judge = null, ILogger? logger = null)
{
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    // The price a no-modal page pays, and how late an async-injected wall can appear and still be closed. A
    // wall already present goes on the first poll; missing a late one rarely costs content (extraction strips
    // overlays), so the window stays short (ModalDismisserTests).
    private const int ModalDetectionWindowMs = 300;

    private const int ModalPollIntervalMs = 75;

    // What the browse envelope reports: the overlays that were closed.
    public async Task<IReadOnlyList<ModalDismissed>> DismissModalsAsync(
        IPage page,
        JudgmentCaller caller,
        CancellationToken ct) =>
        (await DismissAsync(page, caller, ct))
            .Select(outcome => outcome.Dismissed)
            .OfType<ModalDismissed>()
            .ToList();

    // One outcome per overlay the last pass detected: how it was closed, or that it was left standing. No
    // overlay, an empty list. caller (the browsing turn) only ever reaches the judge.
    public async Task<IReadOnlyList<ModalOverlayOutcome>> DismissAsync(
        IPage page,
        JudgmentCaller caller,
        CancellationToken ct)
    {
        var patterns = _defaultPatterns;

        // Each pass is fast and acts only on a real visible overlay, so a content page with modal-ish class
        // names does nothing and a no-modal page polls cheaply until the window.
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var hasOverlay = await DetectOverlayContainersAsync(page, patterns);
            var candidates = patterns.Where((_, i) => hasOverlay[i]).ToList();
            _logger.LogDebug("Modal pass at {ElapsedMs} ms on {Url}: found {Kinds}",
                sw.ElapsedMilliseconds, page.Url, candidates.Count == 0 ? "nothing" : string.Join(", ", candidates.Select(c => c.Type)));

            var outcomes = await DismissInTurnAsync(page, candidates, ct);

            if (outcomes.Any(o => o.Dismissed is not null))
            {
                await SettleAfterDismissalAsync(page, ct);
                return await StillStandingAsync(page, outcomes, caller, ct);
            }

            if (sw.ElapsedMilliseconds >= ModalDetectionWindowMs)
            {
                // No Escape fallback: nothing visible to close. An overlay the last pass detected and neither
                // cheap path closed is the miss this measure counts, and the one thing the judge is asked.
                return await JudgeStandingOverlaysAsync(page, outcomes, caller, ct);
            }

            await Task.Delay(ModalPollIntervalMs, ct);
        }
    }

    private async Task<IReadOnlyList<ModalOverlayOutcome>> DismissInTurnAsync(
        IPage page,
        IReadOnlyList<ModalPattern> candidates,
        CancellationToken ct)
    {
        var outcomes = new List<ModalOverlayOutcome>();
        foreach (var pattern in candidates)
        {
            if (outcomes.Any(o => o.Dismissed is not null)
                && !(await DetectOverlayContainersAsync(page, [pattern]))[0])
            {
                continue;
            }

            outcomes.Add(await TryDismissPatternSafeAsync(page, pattern, ct)
                         ?? ModalOverlayOutcome.LeftStanding(pattern.Type));
        }

        return outcomes;
    }

    // Once per navigation, after the cheap paths had the whole window. Anything but a confident pick of a
    // listed control leaves the page as it was, with the judge's answer on the outcome so the miss still
    // counts. Judged together, two kinds of one wall spent two judgments, and the first click shifted the
    // list the second was about to click into.
    private async Task<IReadOnlyList<ModalOverlayOutcome>> JudgeStandingOverlaysAsync(
        IPage page,
        IReadOnlyList<ModalOverlayOutcome> outcomes,
        JudgmentCaller caller,
        CancellationToken ct)
    {
        if (judge is null || outcomes.All(o => o.Path != ModalDismissalPath.LeftStanding))
        {
            return outcomes;
        }

        var judged = new List<ModalOverlayOutcome>();
        var remaining = outcomes.ToList();
        var settled = false;
        while (remaining.Count > 0)
        {
            var outcome = remaining[0];
            remaining.RemoveAt(0);
            if (outcome.Path != ModalDismissalPath.LeftStanding)
            {
                judged.Add(outcome);
                continue;
            }

            var result = await TryJudgeSafeAsync(page, PatternFor(outcome.Kind), judge, caller, ct);
            judged.Add(result);
            if (result.Dismissed is null || remaining.Count == 0)
            {
                continue;
            }

            await SettleAfterDismissalAsync(page, ct);
            settled = true;
            var stillThere = await DetectOverlayContainersAsync(page, remaining.Select(o => PatternFor(o.Kind)).ToList());
            remaining = remaining.Where((_, index) => stillThere[index]).ToList();
        }

        if (!settled && judged.Any(o => o.Path == ModalDismissalPath.Judgment))
        {
            await SettleAfterDismissalAsync(page, ct);
        }

        return judged;
    }

    // After a cheap path's dismissal: what closed something, plus a judgment for each overlay still on the
    // page, a separate wall that gets the judge as it would have had nothing been dismissed.
    private async Task<IReadOnlyList<ModalOverlayOutcome>> StillStandingAsync(
        IPage page,
        IReadOnlyList<ModalOverlayOutcome> outcomes,
        JudgmentCaller caller,
        CancellationToken ct)
    {
        var standing = outcomes.Where(o => o.Path == ModalDismissalPath.LeftStanding).ToList();
        if (standing.Count == 0)
        {
            return outcomes;
        }

        var stillThere = await DetectOverlayContainersAsync(page, standing.Select(o => PatternFor(o.Kind)).ToList());
        var survivors = standing.Where((_, index) => stillThere[index]).ToList();

        return
        [
            .. outcomes.Where(o => o.Path != ModalDismissalPath.LeftStanding),
            .. await JudgeStandingOverlaysAsync(page, survivors, caller, ct)
        ];
    }

    // Brief wait for the close animation, then an Escape fallback for a sibling modal.
    private async Task SettleAfterDismissalAsync(IPage page, CancellationToken ct)
    {
        await Task.Delay(150, ct);
        try
        {
            await TryEscapeKeyAsync(page, ct);
        }
        catch
        {
            // Ignore escape key failures
        }
    }

    private async Task TryEscapeKeyAsync(IPage page, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await page.Keyboard.PressAsync("Escape");
        await Task.Delay(200, ct);
    }

    private void Passed(ModalPattern pattern, string control, string why) =>
        _logger.LogDebug("Modal {Kind}: {Control} {Why}", pattern.Type, control, why);

    // A Playwright failure's first line and the end of its call log, which names the check that waited.
    private static string Said(Exception ex)
    {
        var lines = ex.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return $"{ex.GetType().Name}: {string.Join(" / ", lines.Take(1).Concat(lines.Skip(1).TakeLast(3)))}";
    }
}
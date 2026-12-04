using Domain.Contracts;
using Infrastructure.HtmlProcessing;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Loading one page on its locked tab, and reading it once it stands still.
public partial class PlaywrightWebBrowser
{
    private async Task<BrowseResult> BrowsePageAsync(
        BrowseRequest request, TabWorkContext ctx, CancellationToken ct, bool mayAskAgain = true,
        bool mayPassGate = true)
    {
        var page = ctx.Page;
        var navigationTimedOut = false;
        IResponse? response = null;

        // Before the goto: a page's inline script can send it on before GotoAsync returns.
        using var selfNavigation = new MainFrameNavigationWatch(page);

        try
        {
            response = await page.GotoAsync(request.Url, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.Commit,
                Timeout = _navigationTimeoutMs
            });
        }
        catch (PlaywrightException ex) when (ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
        {
            // Timed out: proceed with whatever content loaded.
            var currentUrl = page.Url;
            if (!string.IsNullOrEmpty(currentUrl) && currentUrl != "about:blank")
            {
                navigationTimedOut = true;
            }
            else
            {
                await PageReads.EnsureAnsweringAsync(page, _sessions.Time);
                throw;
            }
        }
        catch (TimeoutException)
        {
            var currentUrl = page.Url;
            if (!string.IsNullOrEmpty(currentUrl) && currentUrl != "about:blank")
            {
                navigationTimedOut = true;
            }
            else
            {
                await PageReads.EnsureAnsweringAsync(page, _sessions.Time);
                throw;
            }
        }

        // The commit says what arrived. Camoufox never reports DOMContentLoaded for the image-viewer document a
        // picture's URL renders, so an image document waits for its one image to decode instead.
        var committedType = response?.Headers.GetValueOrDefault("content-type")?.Split(';')[0].Trim();
        if (!navigationTimedOut)
        {
            try
            {
                if (committedType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) is true)
                {
                    await page.WaitForFunctionAsync(
                        "() => { const i = document.querySelector('img'); return !!i && i.complete && i.naturalWidth > 0; }",
                        null,
                        new() { Timeout = _navigationTimeoutMs });
                }
                else
                {
                    // The state, not the event: on a fresh context's first page Playwright sometimes missed a
                    // DOMContentLoaded that fired before it listened, and the wait spent its whole timeout on a
                    // complete document (reported Partial). readyState is the same fact without the race.
                    await page.WaitForFunctionAsync(
                        "() => document.readyState === 'interactive' || document.readyState === 'complete'",
                        null,
                        new() { Timeout = _navigationTimeoutMs });
                }
            }
            catch (TimeoutException)
            {
                navigationTimedOut = true;
            }
            catch (PlaywrightException ex) when (ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
            {
                navigationTimedOut = true;
            }
        }

        var html = await PageReads.ContentAsync(page, _sessions.Time);
        var captchaRetries = 0;
        while (ContainsCaptcha(html) && captchaRetries < MaxCaptchaRetries)
        {
            var captchaResult = await TrySolveCaptchaAsync(page, request.Url, html, ct);
            if (!captchaResult.Solved)
            {
                return new BrowseResult(
                    SessionId: request.SessionId,
                    Url: page.Url,
                    Status: BrowseStatus.CaptchaRequired,
                    Title: null,
                    Content: captchaResult.Message,
                    ContentLength: 0,
                    Truncated: false,
                    Metadata: null,
                    StructuredData: null,
                    DismissedModals: null,
                    ErrorMessage: captchaResult.Message
                );
            }

            // The reload's response replaces the challenge's 403, or the envelope reports an http error over
            // the content the solve unlocked.
            var reloaded = await page.ReloadAsync(new PageReloadOptions
            { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = _navigationTimeoutMs });
            response = reloaded ?? response;
            html = await PageReads.ContentAsync(page, _sessions.Time);
            captchaRetries++;
        }

        // A passed gate lands elsewhere (the shop's home page), so the page is asked for again, once: a gate
        // that comes back is what the browse reports.
        if (mayPassGate && ClickThroughGateForm(html, page.Url) is { } gate && await PassClickThroughGateAsync(page, gate))
        {
            return await BrowsePageAsync(request, ctx, ct, mayAskAgain, mayPassGate: false);
        }

        // One event per detected overlay, whatever became of it: the count is of walls, not of browses.
        var overlays = await _modalDismisser.DismissAsync(page, request.Caller, ct);
        foreach (var overlay in overlays)
        {
            _metricsPublisher.Publish(overlay.ToEvent());
        }

        var dismissedModals = overlays.Select(o => o.Dismissed).OfType<ModalDismissed>().ToList();

        // Before StripDomNoiseAsync removes the ld+json <script> tags.
        var structuredData = ExtractStructuredData(html);

        if (request.ScrollToLoad)
        {
            await ScrollToLoadAsync(page, request.ScrollSteps, ct);
        }

        await WaitForDomStabilityAsync(page, ct: ct);

        // A page that looks settled may already have sent itself on, its next document not yet answered (a bot
        // check whose server is slow): read now, the browse would extract the check. Firefox can show such a
        // page complete with no request yet in flight; it says it is leaving (LeavingMark), waited out alike.
        for (var followed = 0; !navigationTimedOut && followed < MaxFollowedNavigations && await IsLeavingAsync(page, selfNavigation); followed++)
        {
            await selfNavigation.WaitAsync(_selfNavigationDeadline, ct);
            await WaitForReadyStateAsync(page);
            await WaitForDomStabilityAsync(page, ct: ct);
        }

        // A bot check answers 200, its script sends the page on, and the server refuses that follow-up while
        // leaving behind what lets the next visit through (Reddit, every session's first browse). So a page whose
        // own script moved it onto an error is asked for once more; landing there again reports the error.
        var settledStatus = await SettledStatusAsync(page, response);
        if (mayAskAgain && MovedItselfOntoAnError(request.Url, response, page.Url, settledStatus))
        {
            return await BrowsePageAsync(request, ctx, ct, mayAskAgain: false, mayPassGate);
        }

        // Noise would spend the content budget. After the scroll and the stability wait, so images the scroll
        // lazy-loaded are measured and stamped, on exactly the pages scrollToLoad targets.
        await ctx.StampAsync(start => StripDomNoiseAsync(page, start));

        html = await PageReads.ContentAsync(page, _sessions.Time);
        var processed = await HtmlProcessor.ProcessAsync(request, html, ct);

        var status = navigationTimedOut || processed.IsPartial
            ? BrowseStatus.Partial
            : BrowseStatus.Success;

        var errorMessage = processed.ErrorMessage;
        if (navigationTimedOut)
        {
            var timeoutMsg = "Page did not fully load (DOMContentLoaded timeout). Content may be incomplete.";
            errorMessage = string.IsNullOrEmpty(errorMessage) ? timeoutMsg : $"{timeoutMsg} {errorMessage}";
        }

        return new BrowseResult(
            SessionId: request.SessionId,
            Url: page.Url,
            Status: status,
            Title: processed.Title,
            Content: processed.Content,
            ContentLength: processed.ContentLength,
            Truncated: processed.Truncated,
            Metadata: processed.Metadata,
            StructuredData: structuredData.Count > 0 ? structuredData : null,
            DismissedModals: dismissedModals,
            ErrorMessage: errorMessage
        )
        {
            ImageCount = processed.ImageCount,
            ImagesBeyondWindow = processed.ImagesBeyondWindow,
            NextOffset = processed.NextOffset,
            HttpStatus = settledStatus
        };
    }

    // The committed response's status, unless the page has since navigated itself on or the goto gave no
    // response: then only the page can say, and one that cannot (an image document, a torn-down context)
    // keeps the commit's.
    internal static async Task<int?> SettledStatusAsync(IPage page, IResponse? response)
    {
        if (response is not null && page.Url == response.Url)
        {
            return response.Status;
        }

        try
        {
            return await page.EvaluateAsync<int?>(
                "() => performance.getEntriesByType('navigation')[0]?.responseStatus || null") ?? response?.Status;
        }
        catch (PlaywrightException)
        {
            return response?.Status;
        }
    }

    // The committed document answered fine and the settled one did not. With no committed response (a script
    // sent the page on first), a page at another address than asked moved itself there (SettledDocumentTests).
    internal static bool MovedItselfOntoAnError(string asked, IResponse? committed, string landed, int? settled) =>
        settled >= 400 && (committed is { Status: < 400 } || committed is null && landed != asked);
}
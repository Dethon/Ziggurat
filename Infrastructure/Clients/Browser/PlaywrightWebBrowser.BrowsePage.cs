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
        catch (PlaywrightException ex) when (ex.Message.Contains(DownloadStarting, StringComparison.Ordinal))
        {
            // The address is a file, which the browser is keeping: the answer waits for it and says where.
            var failure = DescribeNavigationError(ex.Message);
            return CreateErrorResult(request.SessionId, request.Url, failure.Message) with
            {
                Failure = failure.Kind,
                Downloads = await ctx.TakeDownloadsAsync(_downloadEventGrace)
            };
        }
        catch (PlaywrightException ex) when (ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase))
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

        // Camoufox never reports DOMContentLoaded for an image document, so it waits for its image to decode.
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
                    // The state, not the event: Playwright can miss a DOMContentLoaded fired before it listened
                    // (a fresh context's first page) and wait out its timeout on a complete document.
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

        return await ReadLoadedPageAsync(
            request, ctx, response, navigationTimedOut, selfNavigation, mayAskAgain, mayPassGate, mayReload: true, ct);
    }

    // The page an action left the tab on, read without asking the site for it again: reloading a posted form's
    // answer posts the form again, which is a second order. So nothing that loads applies — neither retry of
    // the address, nor the reload after a captcha solve: a gate, an error or a challenge standing there is what
    // the action led to, and is read as it stands.
    private async Task<BrowseResult> ReadPageInPlaceAsync(BrowseRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        using var selfNavigation = new MainFrameNavigationWatch(ctx.Page);
        await WaitForReadyStateAsync(ctx.Page);
        return await ReadLoadedPageAsync(
            request, ctx, response: null, navigationTimedOut: false, selfNavigation,
            mayAskAgain: false, mayPassGate: false, mayReload: false, ct);
    }

    private async Task<BrowseResult> ReadLoadedPageAsync(
        BrowseRequest request, TabWorkContext ctx, IResponse? response, bool navigationTimedOut,
        MainFrameNavigationWatch selfNavigation, bool mayAskAgain, bool mayPassGate, bool mayReload,
        CancellationToken ct)
    {
        var page = ctx.Page;
        var html = await PageReads.ContentAsync(page, _sessions.Time);
        var captchaRetries = 0;
        // Its challenge is always a refusal: a page that answered fine carries DataDome's script as any other's.
        while (mayReload && response is not { Ok: true } && ContainsCaptcha(html) && captchaRetries < MaxCaptchaRetries)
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
                )
                {
                    Wall = (await BotWalls.SettleAsync(page, TimeSpan.Zero, _sessions.Time, ct)).Wall
                           ?? new BotWall("DataDome", BotWallKind.Person)
                };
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

        var (wall, cleared) = await BotWalls.SettleAsync(page, BotWalls.Patience, _sessions.Time, ct);
        if (cleared)
        {
            // The page behind the check, under the same address: what the check answered says nothing of it.
            response = null;
            await WaitForReadyStateAsync(page);
            html = await PageReads.ContentAsync(page, _sessions.Time);
        }

        // One event per detected overlay, whatever became of it: the count is of walls, not of browses. A
        // check's own controls are not an overlay's.
        var overlays = wall is null ? await _modalDismisser.DismissAsync(page, request.Caller, ct) : [];
        foreach (var overlay in overlays)
        {
            _metricsPublisher.Publish(overlay.ToEvent());
        }

        var dismissedModals = overlays.Select(o => o.Dismissed).OfType<ModalDismissed>().ToList();

        var structuredData = ExtractStructuredData(html);

        if (request.ScrollToLoad)
        {
            await ScrollToLoadAsync(page, request.ScrollSteps, ct);
        }

        await WaitForDomStabilityAsync(page, ct: ct);

        // A settled-looking page may already have sent itself on (a slow bot check): read now, the browse would
        // extract the check. Firefox can show it complete with nothing in flight, hence LeavingMark.
        for (var followed = 0; !navigationTimedOut && followed < MaxFollowedNavigations && await IsLeavingAsync(page, selfNavigation); followed++)
        {
            if (!await selfNavigation.WaitAsync(_selfNavigationDeadline, ct))
            {
                // Never answered: what is on screen is read, and nothing waits for it a second time.
                await UnsayLeavingAsync(page);
                break;
            }

            await WaitForReadyStateAsync(page);
            await WaitForDomStabilityAsync(page, ct: ct);
        }

        // A bot check (Reddit) refuses its own script's follow-up while setting what lets the next visit through,
        // so a page that moved itself onto an error is asked for once more.
        var settledStatus = await SettledStatusAsync(page, response);
        if (mayAskAgain && MovedItselfOntoAnError(request.Url, response, page.Url, settledStatus))
        {
            return await BrowsePageAsync(request, ctx, ct, mayAskAgain: false, mayPassGate);
        }

        // One the page's own script moved it to, after it was first looked at.
        if (wall is null)
        {
            (wall, cleared) = await BotWalls.SettleAsync(page, BotWalls.Patience, _sessions.Time, ct);
            if (cleared)
            {
                await WaitForReadyStateAsync(page);
                await WaitForDomStabilityAsync(page, ct: ct);
                settledStatus = await SettledStatusAsync(page, null);
            }
        }

        // After the scroll and the stability wait, so lazy-loaded images are measured and stamped.
        await ctx.StampAsync(start => MarkForReadingAsync(page, start));

        html = await PageReads.ContentAsync(page, _sessions.Time);
        var processed = await HtmlProcessor.ProcessAsync(request, html, ct, AddressOf(page));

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
            HttpStatus = settledStatus,
            Wall = wall,
            Dialogs = ctx.TakeDialogs()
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
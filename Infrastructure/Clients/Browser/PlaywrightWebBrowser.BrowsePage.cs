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
        using var arrival = PageArrival.AtNewPage(ctx, _selfNavigationDeadline);
        bool loaded;
        try
        {
            arrival.Answered(await page.GotoAsync(request.Url, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.Commit,
                Timeout = _navigationTimeoutMs
            }));
            loaded = await IsLoadedAsync(page, arrival.Response);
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
        catch (Exception ex) when (IsTimeout(ex))
        {
            if (page.Url is null or "" or "about:blank")
            {
                await PageReads.EnsureAnsweringAsync(page, _sessions.Time);
                throw;
            }

            loaded = false;
        }

        if (!loaded)
        {
            arrival.GiveUp();
        }

        return await ReadLoadedPageAsync(
            request, ctx, arrival, loaded, mayAskAgain, mayPassGate, mayReload: true, ct);
    }

    private static bool IsTimeout(Exception ex) =>
        ex is TimeoutException
        || (ex is PlaywrightException && ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase));

    // Whether the committed document came in time. Camoufox never reports DOMContentLoaded for an image document,
    // so that waits for its image to decode.
    private async Task<bool> IsLoadedAsync(IPage page, IResponse? response)
    {
        var committedType = response?.Headers.GetValueOrDefault("content-type")?.Split(';')[0].Trim();
        if (committedType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) is not true)
        {
            return await PageSettling.ReadyAsync(page, TimeSpan.FromMilliseconds(_navigationTimeoutMs));
        }

        await page.WaitForFunctionAsync(
            "() => { const i = document.querySelector('img'); return !!i && i.complete && i.naturalWidth > 0; }",
            null,
            new() { Timeout = _navigationTimeoutMs });
        return true;
    }

    // The page an action left the tab on, read without asking the site for it again: reloading a posted form's
    // answer posts the form again, which is a second order. So nothing that loads applies — neither retry of
    // the address, nor the reload after a captcha solve: a gate, an error or a challenge standing there is what
    // the action led to, and is read as it stands.
    private async Task<BrowseResult> ReadPageInPlaceAsync(BrowseRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        using var arrival = PageArrival.AtNewPage(ctx, _selfNavigationDeadline);
        await PageSettling.ReadyAsync(ctx.Page);
        return await ReadLoadedPageAsync(
            request, ctx, arrival, loaded: true, mayAskAgain: false, mayPassGate: false, mayReload: false, ct);
    }

    private async Task<BrowseResult> ReadLoadedPageAsync(
        BrowseRequest request, TabWorkContext ctx, PageArrival arrival, bool loaded, bool mayAskAgain,
        bool mayPassGate, bool mayReload, CancellationToken ct)
    {
        var page = ctx.Page;
        var html = await PageReads.ContentAsync(page, _sessions.Time);

        // A new document has no mark of an earlier reading.
        if (arrival.Response is null && ReadMarkOf(html) is not null)
        {
            arrival.KeptItsDocument();
        }

        var captchaRetries = 0;
        // Its challenge is always a refusal: a page that answered fine carries DataDome's script as any other's.
        while (mayReload && captchaRetries < MaxCaptchaRetries && ContainsCaptcha(html)
               && await PageArrival.SettledStatusAsync(page, arrival.Response, ctx.Time) is not (>= 200 and < 300))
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
            arrival.Answered(await page.ReloadAsync(new PageReloadOptions
            { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = _navigationTimeoutMs }) ?? arrival.Response);
            html = await PageReads.ContentAsync(page, _sessions.Time);
            captchaRetries++;
        }

        // A passed gate lands elsewhere (the shop's home page), so the page is asked for again, once: a gate
        // that comes back is what the browse reports.
        if (mayPassGate && ClickThroughGateForm(html, page.Url) is { } gate && await PassClickThroughGateAsync(page, gate))
        {
            return await BrowsePageAsync(request, ctx, ct, mayAskAgain, mayPassGate: false);
        }

        // Before the overlays: a check's own controls are not an overlay's.
        var (wall, cleared) = await arrival.PastTheWallAsync(ct);
        if (cleared)
        {
            html = await PageReads.ContentAsync(page, _sessions.Time);
        }

        // One event per detected overlay, whatever became of it: the count is of walls, not of browses.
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

        var landing = await arrival.SettleAsync(ct);

        // A bot check (Reddit) refuses its own script's follow-up while setting what lets the next visit through,
        // so a page that moved itself onto an error is asked for once more.
        if (mayAskAgain && MovedItselfOntoAnError(request.Url, arrival.Response, landing))
        {
            return await BrowsePageAsync(request, ctx, ct, mayAskAgain: false, mayPassGate);
        }

        // After the scroll and the stability wait, so lazy-loaded images are measured and stamped.
        await ctx.StampAsync(start => MarkForReadingAsync(page, start));

        html = await PageReads.ContentAsync(page, _sessions.Time);
        var processed = await HtmlProcessor.ProcessAsync(request, html, ct, AddressOf(page));

        var status = loaded && !processed.IsPartial
            ? BrowseStatus.Success
            : BrowseStatus.Partial;

        var errorMessage = processed.ErrorMessage;
        if (!loaded)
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
            HttpStatus = landing.HttpStatus,
            Wall = landing.Wall,
            Dialogs = ctx.TakeDialogs()
        };
    }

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

    // The committed document answered fine and the settled one did not. With no committed response (a script
    // sent the page on first), a page at another address than asked moved itself there (SettledDocumentTests).
    internal static bool MovedItselfOntoAnError(string asked, IResponse? committed, Landing landing) =>
        landing.HttpStatus >= 400 && (committed is { Status: < 400 } || (committed is null && landing.At != asked));
}
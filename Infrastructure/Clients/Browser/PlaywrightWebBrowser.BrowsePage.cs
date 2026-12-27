using Domain.Contracts;
using Infrastructure.HtmlProcessing;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Loading one page on its locked tab, and reading it once it stands still.
public partial class PlaywrightWebBrowser
{
    private async Task<BrowseResult> BrowsePageAsync(
        BrowseRequest request, TabWorkContext ctx, AsksLeft left, CancellationToken ct, bool reload = false)
    {
        var page = ctx.Page;
        using var arrival = PageArrival.AtNewPage(ctx, _selfNavigationDeadline);
        bool loaded;
        try
        {
            // To the address a tab is at already, with a fragment, a load is a move within the page there.
            arrival.Answered(reload
                ? await page.Playwright.ReloadAsync(new PageReloadOptions
                {
                    WaitUntil = WaitUntilState.Commit,
                    Timeout = _navigationTimeoutMs
                })
                : await page.Playwright.GotoAsync(request.Url, new PageGotoOptions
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
                await page.EnsureAnsweringAsync();
                throw;
            }

            loaded = false;
        }

        if (!loaded)
        {
            arrival.GiveUp();
        }

        return await ReadLoadedPageAsync(request, ctx, arrival, loaded, left, ct);
    }

    private static bool IsTimeout(Exception ex) =>
        ex is TimeoutException
        || (ex is PlaywrightException && ex.Message.Contains("Timeout", StringComparison.OrdinalIgnoreCase));

    // Whether the committed document came in time. Camoufox never reports DOMContentLoaded for an image document,
    // so that waits for its image to decode.
    private async Task<bool> IsLoadedAsync(BoundedPage page, IResponse? response)
    {
        var committedType = response?.Headers.GetValueOrDefault("content-type")?.Split(';')[0].Trim();
        if (committedType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) is not true)
        {
            return await PageSettling.ReadyAsync(page, TimeSpan.FromMilliseconds(_navigationTimeoutMs));
        }

        await page.Playwright.WaitForFunctionAsync(
            "() => { const i = document.querySelector('img'); return !!i && i.complete && i.naturalWidth > 0; }",
            null,
            new() { Timeout = _navigationTimeoutMs });
        return true;
    }

    // The page an action left the tab on, read without asking the site for it again: reloading a posted form's
    // answer posts the form again, which is a second order. So nothing is left to ask with: a wall or an error
    // standing there is what the action led to, and is read as it stands.
    private async Task<BrowseResult> ReadPageInPlaceAsync(BrowseRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        using var arrival = PageArrival.AtNewPage(ctx, _selfNavigationDeadline);
        await PageSettling.ReadyAsync(ctx.Page);
        return await ReadLoadedPageAsync(request, ctx, arrival, loaded: true, left: null, ct);
    }

    private async Task<BrowseResult> ReadLoadedPageAsync(
        BrowseRequest request, TabWorkContext ctx, PageArrival arrival, bool loaded, AsksLeft? left, CancellationToken ct)
    {
        var page = ctx.Page;

        // Before the overlays: a check's own controls are not an overlay's.
        var (wall, _) = await arrival.PastTheWallAsync(ct);
        string? stillStands = null;
        if (left is not null && wall is not null)
        {
            var passed = await _wallPass.TryAsync(page, wall, left, ct);
            if (passed.Next is { } next)
            {
                return await BrowsePageAsync(request, ctx, next, ct, passed.Reload);
            }

            stillStands = passed.Why;
        }

        var html = await page.ContentAsync();

        // A new document has no mark of an earlier reading.
        if (arrival.Response is null && ReadMarkOf(html) is not null)
        {
            arrival.KeptItsDocument();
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
        // so a page that moved itself onto an error is asked for once more. Not one a wall stands on: its status is
        // the wall's, and whatever gets past one was tried.
        if (wall is null && left is { AfterAnError: true } && MovedItselfOntoAnError(request.Url, arrival.Response, landing))
        {
            return await BrowsePageAsync(request, ctx, left with { AfterAnError = false }, ct);
        }

        // After the scroll and the stability wait, so lazy-loaded images are measured and stamped.
        await ctx.StampAsync(start => MarkForReadingAsync(page, start));

        html = await PageCopy.OfAsync(page, request.Selector);
        var processed = await HtmlProcessor.ProcessAsync(request, html, ct, AddressOf(page));

        var status = loaded && !processed.IsPartial
            ? BrowseStatus.Success
            : BrowseStatus.Partial;

        var unloaded = loaded ? null : "Page did not fully load (DOMContentLoaded timeout). Content may be incomplete.";
        var errorMessage = string.Join(
            ' ', new[] { stillStands, unloaded, processed.ErrorMessage }.Where(said => !string.IsNullOrEmpty(said)));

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
            ErrorMessage: errorMessage.Length > 0 ? errorMessage : null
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

    private static async Task ScrollToLoadAsync(BoundedPage page, int scrollSteps, CancellationToken ct)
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
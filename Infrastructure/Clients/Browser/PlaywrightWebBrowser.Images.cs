using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// view_image's fetches and web_screenshot (web-images.md).
public partial class PlaywrightWebBrowser
{
    // Through the page that listed the picture: many images are served only with its cookies, referer and
    // fingerprint (a bare HttpClient gets a 403 or a placeholder pixel), and the ref resolves against the live
    // DOM, so no URL has to enter the model's context.
    public async Task<ImageFetchResult> FetchImagesAsync(
        ImageFetchRequest request, CancellationToken ct = default)
    {
        if (request.Refs.Count == 0)
        {
            return new ImageFetchResult(request.SessionId, [],
                SessionMissing: _sessions.Get(request.SessionId) is null);
        }

        // Sequential: eight fetches at once out of one context read as a burst to a rate-limiting site. One
        // routed run per ref, so each wall falls out per image, and peeking at an old tab's picture refocuses it.
        var images = new List<FetchedImage>(request.Refs.Count);
        foreach (var imageRef in request.Refs)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await _sessions.OnRefAsync(request.SessionId, imageRef, StampPolicy.None,
                ctx => FetchOneAsync(ctx.Page, imageRef), ct);

            switch (outcome)
            {
                case TabOutcome<FetchedImage>.Ran ran:
                    images.Add(ran.Result);
                    break;
                case TabOutcome<FetchedImage>.Superseded superseded:
                    images.Add(new FetchedImage(imageRef, null, null,
                        ImageFetchStatus.RefSuperseded, Url: superseded.Url));
                    break;
                case TabOutcome<FetchedImage>.Closed closed:
                    images.Add(new FetchedImage(imageRef, null, null,
                        ImageFetchStatus.RefClosed, Url: closed.Url));
                    break;
                case TabOutcome<FetchedImage>.Unresponsive hung:
                    // Its tab is closed now.
                    images.Add(new FetchedImage(imageRef, null, null,
                        ImageFetchStatus.RefClosed, Url: hung.Url));
                    break;
                default:
                    // No session, or no tab left to answer from.
                    return new ImageFetchResult(request.SessionId, [], SessionMissing: true);
            }
        }

        return new ImageFetchResult(request.SessionId, images);
    }

    // Inside the locked tab work, so the page cannot change between the descent's rungs.
    private static async Task<FetchedImage> FetchOneAsync(IPage page, string imageRef)
    {
        try
        {
            return await ImageAcquisition.FetchAsync(new PlaywrightImageProbe(page), imageRef);
        }
        catch (PlaywrightException)
        {
            return new FetchedImage(imageRef, null, null, ImageFetchStatus.SiteRefused);
        }
    }

    // The current tab, as web_snapshot and back address it. Moves nothing but the scroll it was asked for: a
    // screenshot between two fills must leave the form's refs standing.
    public async Task<ScreenshotResult> ScreenshotAsync(ScreenshotRequest request, CancellationToken ct = default)
    {
        try
        {
            var outcome = await _sessions.OnCurrentTabAsync(request.SessionId, StampPolicy.None,
                ctx => CaptureScreenAsync(request, ctx.Page), ct);

            return outcome switch
            {
                TabOutcome<ScreenshotResult>.Ran ran => ran.Result,
                TabOutcome<ScreenshotResult>.Closed closed => new ScreenshotResult(
                    request.SessionId, ScreenshotStatus.TabClosed, Url: closed.Url),
                TabOutcome<ScreenshotResult>.Unresponsive hung => new ScreenshotResult(
                    request.SessionId, ScreenshotStatus.Error, Url: hung.Url,
                    ErrorMessage: UnresponsiveMessage(hung.Url)),
                _ => new ScreenshotResult(request.SessionId, ScreenshotStatus.SessionNotFound)
            };
        }
        catch (Exception ex) when (IsConnectionClosed(ex))
        {
            _sessions.Remove(request.SessionId);
            return new ScreenshotResult(request.SessionId, ScreenshotStatus.SessionNotFound);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return new ScreenshotResult(request.SessionId, ScreenshotStatus.Error, ErrorMessage: ex.Message);
        }
    }

    // A screen is a viewport's height of the document. JPEG: a 1920x1080 PNG of a photo-heavy page runs to
    // megabytes the model sees no better.
    private static async Task<ScreenshotResult> CaptureScreenAsync(ScreenshotRequest request, IPage page)
    {
        var position = await page.EvaluateAsync<int[]>(ScreenPositionScript, request.Screen);
        var bytes = await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Type = ScreenshotType.Jpeg,
            Quality = ScreenshotQuality,
            Timeout = ScreenshotTimeoutMs
        });

        return new ScreenshotResult(
            request.SessionId, ScreenshotStatus.Success, BrowserSessionManager.SafeUrl(page),
            await page.TitleAsync(), "image/jpeg", bytes)
        {
            Screen = position[0],
            Screens = position[1]
        };
    }

    private const int ScreenshotQuality = 80;
    private const int ScreenshotTimeoutMs = 10_000;

    // Scrolls to the screen asked for (the last, past the end), then answers [screen, screens]. By the
    // document's own scroll: a page scrolling an inner pane is one screen. Instant, or smooth scrolling is
    // photographed mid-way. Pictures the scroll lazily loads are waited for, briefly.
    private const string ScreenPositionScript =
        """
        async (screen) => {
            const viewport = window.innerHeight || 1;
            const height = Math.max(
                document.documentElement?.scrollHeight ?? 0, document.body?.scrollHeight ?? 0);
            const screens = Math.max(1, Math.ceil(height / viewport));
            if (screen != null) {
                window.scrollTo({ top: (Math.min(screen, screens) - 1) * viewport, behavior: 'instant' });
                await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
                const pending = [...document.images].filter(img => {
                    const box = img.getBoundingClientRect();
                    return !img.complete && box.bottom > 0 && box.top < viewport;
                });
                await Promise.race([
                    Promise.all(pending.map(img => new Promise(r => {
                        img.addEventListener('load', r, { once: true });
                        img.addEventListener('error', r, { once: true });
                    }))),
                    new Promise(r => setTimeout(r, 3000))
                ]);
            }
            // The last screen is usually a partial one, so the scroll can never reach its top:
            // a view at the bottom is the last screen, whatever the division says.
            const atBottom = window.scrollY + viewport >= height - 1;
            return [atBottom ? screens : Math.min(screens, Math.round(window.scrollY / viewport) + 1), screens];
        }
        """;
}
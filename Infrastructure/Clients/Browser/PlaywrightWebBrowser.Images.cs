using System.Text.Json;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// view_image's fetches and web_screenshot (web-images.md).
public partial class PlaywrightWebBrowser
{
    // Through the page that listed the picture: many images are served only with its cookies and referer, and
    // the ref resolves against the live DOM, so no URL enters the model's context.
    public async Task<ImageFetchResult> FetchImagesAsync(
        ImageFetchRequest request, CancellationToken ct = default)
    {
        if (request.Refs.Count == 0)
        {
            return new ImageFetchResult(request.SessionId, [],
                SessionMissing: _sessions.Get(request.SessionId) is null);
        }

        // Sequential: parallel fetches out of one context read as a burst to a rate-limiting site. One routed
        // run per ref, so each wall falls out per image and peeking at an old tab's picture refocuses it.
        var images = new List<FetchedImage>(request.Refs.Count);
        foreach (var imageRef in request.Refs)
        {
            ct.ThrowIfCancellationRequested();
            TabOutcome<FetchedImage> outcome;
            try
            {
                outcome = await _sessions.OnRefAsync(request.SessionId, imageRef, StampPolicy.None,
                    ctx => FetchOneAsync(ctx.Page, imageRef), ct);
            }
            catch (PlaywrightException ex) when (IsConnectionClosed(ex))
            {
                _sessions.Remove(request.SessionId);
                return new ImageFetchResult(request.SessionId, [], SessionMissing: true);
            }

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
                    images.Add(new FetchedImage(imageRef, null, null,
                        ImageFetchStatus.Unresponsive, Url: hung.Url));
                    break;
                case TabOutcome<FetchedImage>.WithThePerson theirs:
                    images.Add(new FetchedImage(imageRef, null, null,
                        ImageFetchStatus.WithThePerson, Url: theirs.Url));
                    break;
                default:
                    // No session, or no tab left to answer from.
                    return new ImageFetchResult(request.SessionId, [], SessionMissing: true);
            }
        }

        return new ImageFetchResult(request.SessionId, images);
    }

    // Inside the locked tab work, so the page cannot change between the descent's rungs.
    private static async Task<FetchedImage> FetchOneAsync(BoundedPage page, string imageRef)
    {
        try
        {
            return await ImageAcquisition.FetchAsync(new PlaywrightImageProbe(page), imageRef);
        }
        catch (PlaywrightException ex) when (!IsConnectionClosed(ex))
        {
            return new FetchedImage(imageRef, null, null, ImageFetchStatus.SiteRefused);
        }
    }

    // Moves nothing but the scroll asked for: a screenshot between two fills must leave the form's refs standing.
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
                    request.SessionId, ScreenshotStatus.Unresponsive, Url: hung.Url,
                    ErrorMessage: UnresponsiveMessage(hung.Url)),
                TabOutcome<ScreenshotResult>.WithThePerson theirs => new ScreenshotResult(
                    request.SessionId, ScreenshotStatus.WithThePerson, Url: theirs.Url,
                    ErrorMessage: WithThePersonMessage(theirs.Url)),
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

    // JPEG: a PNG of a photo-heavy page runs to megabytes the model sees no better.
    private static async Task<ScreenshotResult> CaptureScreenAsync(ScreenshotRequest request, BoundedPage page)
    {
        var position = await page.EvaluateAsync<int[]>(ScreenPositionScript, request.Screen);
        int? marks = request.Marked ? await DrawMarksAsync(page) : null;
        byte[] bytes;
        try
        {
            bytes = await page.Playwright.ScreenshotAsync(new PageScreenshotOptions
            {
                Type = ScreenshotType.Jpeg,
                Quality = ScreenshotQuality,
                Timeout = ScreenshotTimeoutMs
            });
        }
        finally
        {
            if (marks is not null)
            {
                await page.EvaluateAsync(EraseMarksScript);
            }
        }

        return new ScreenshotResult(
            request.SessionId, ScreenshotStatus.Success, BrowserSessionManager.SafeUrl(page.Playwright),
            await page.EvaluateAsync<string>("() => document.title"), "image/jpeg", bytes)
        {
            Screen = position[0],
            Screens = position[1],
            Width = position[2],
            Height = position[3],
            Marks = marks
        };
    }

    private const string MarksAttribute = "data-ziggurat-marks";

    // Each stamped element on screen in this document, in its own viewport's pixels. Nothing is stamped
    // here: a picture numbers what a snapshot numbered.
    private const string MarkRectsScript = $$"""
        () => {
            {{RefScripts.Deep}}
            const marks = [];
            eachDeep(el => {
                const ref = el.getAttribute('data-ref');
                if (!ref) return;
                const box = el.getBoundingClientRect();
                if (box.width < 1 || box.height < 1) return;
                if (box.bottom <= 0 || box.right <= 0 || box.top >= innerHeight || box.left >= innerWidth) return;
                const style = getComputedStyle(el);
                if (style.visibility === 'hidden' || style.opacity === '0') return;
                marks.push({ ref, x: box.left, y: box.top, w: box.width, h: box.height });
            });
            return marks;
        }
        """;

    // Drawn in a closed shadow root over the page: the page's own styles and scripts neither reach the
    // boxes nor find them, and nothing of the page is moved by them.
    private const string DrawMarksScript = $$"""
        (marks) => {
            const host = document.createElement('div');
            host.setAttribute('{{MarksAttribute}}', '');
            host.style.cssText = 'position:fixed;inset:0;z-index:2147483647;pointer-events:none;';
            const root = host.attachShadow({ mode: 'closed' });
            for (const mark of marks) {
                const box = document.createElement('div');
                box.style.cssText = 'position:absolute;box-sizing:border-box;border:2px solid #d0006f;'
                    + `left:${mark.x}px;top:${mark.y}px;width:${mark.w}px;height:${mark.h}px;`;
                const tag = document.createElement('span');
                tag.textContent = mark.ref.replace(/^e-/, '');
                // Outside the box, above it or under it at the top of the screen: inside, the number covered
                // the first letters of the element's own words.
                tag.style.cssText = 'position:absolute;left:-2px;' + (mark.y >= 16 ? 'top:-16px;' : 'top:100%;')
                    + 'font:bold 12px/14px sans-serif;color:#fff;background:#d0006f;padding:0 3px;white-space:nowrap;';
                box.appendChild(tag);
                root.appendChild(box);
            }
            document.documentElement.appendChild(host);
            return new Promise(drawn => requestAnimationFrame(() => requestAnimationFrame(() => drawn(marks.length))));
        }
        """;

    private const string EraseMarksScript =
        $"() => document.querySelectorAll('[{MarksAttribute}]').forEach(host => host.remove())";

    private sealed record MarkRect(string Ref, double X, double Y, double W, double H);

    // A frame's elements are placed by where its frame is drawn, and cut to it: what a frame has scrolled
    // out of its own box is not on screen.
    private static async Task<int> DrawMarksAsync(BoundedPage page)
    {
        var marks = await Task.WhenAll(page.Frames.Select(FramedMarksAsync).Prepend(OwnMarksAsync(page.Main))
            .Select(found => found.IfBetweenDocumentsAsync([])));

        // Spelled as the script reads them.
        return await page.EvaluateAsync<int>(
            DrawMarksScript,
            marks.SelectMany(found => found)
                .Select(mark => new { @ref = mark.Ref, x = mark.X, y = mark.Y, w = mark.W, h = mark.H }).ToList());
    }

    private static async Task<IReadOnlyList<MarkRect>> OwnMarksAsync(BoundedFrame document) =>
    [
        .. (await document.EvaluateAsync<JsonElement>(MarkRectsScript)).EnumerateArray()
            .Select(mark => new MarkRect(
                mark.GetProperty("ref").GetString()!, mark.GetProperty("x").GetDouble(),
                mark.GetProperty("y").GetDouble(), mark.GetProperty("w").GetDouble(),
                mark.GetProperty("h").GetDouble()))
    ];

    private static async Task<IReadOnlyList<MarkRect>> FramedMarksAsync(BoundedFrame frame)
    {
        var own = await OwnMarksAsync(frame);
        return own.Count == 0 || await (await frame.OwnerAsync()).BoxAsync() is not { } at
            ? []
            :
            [
                .. own.Select(mark => mark with { X = mark.X + at.X, Y = mark.Y + at.Y })
                    .Where(mark => mark.X < at.X + at.Width && mark.Y < at.Y + at.Height)
            ];
    }

    private const int ScreenshotQuality = 80;
    private const int ScreenshotTimeoutMs = 10_000;

    // Answers [screen, screens, width, height] by the document's own scroll, so a page scrolling an inner pane is one screen.
    // Instant, or smooth scrolling is photographed mid-way.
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
            return [atBottom ? screens : Math.min(screens, Math.round(window.scrollY / viewport) + 1), screens,
                    window.innerWidth, window.innerHeight];
        }
        """;
}
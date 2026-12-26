using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.Judgments;
using Domain.Tools.Web;
using Infrastructure.HtmlProcessing;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// web_browse's entry: a load, or a later window of the page a tab already shows; and the error envelopes.
public partial class PlaywrightWebBrowser
{
    public async Task<BrowseResult> NavigateAsync(BrowseRequest request, CancellationToken ct = default)
    {
        if (!ValidateUrl(request.Url))
        {
            return CreateErrorResult(request.SessionId, request.Url,
                "Invalid URL. Only http and https URLs are supported.");
        }

        try
        {
            // Serialized per tab inside, so browses of different URLs run in parallel.
            return await ExecuteWithReconnectAsync(() => NavigateOnceAsync(request, ct));
        }
        catch (PersonStateUnreadableException ex)
        {
            return CreateErrorResult(request.SessionId, request.Url, ex.Message) with
            {
                Status = BrowseStatus.LoginsUnreadable
            };
        }
        catch (PlaywrightException ex) when (IsConnectionClosed(ex))
        {
            return CreateErrorResult(request.SessionId, request.Url,
                "The browser connection dropped while loading the page and could not recover. " +
                "This usually means the page itself crashed the browser; try a different URL or try again later.");
        }
        catch (PlaywrightException ex)
        {
            var failure = DescribeNavigationError(ex.Message);
            return CreateErrorResult(request.SessionId, request.Url, failure.Message) with { Failure = failure.Kind };
        }
        catch (TimeoutException)
        {
            return CreateErrorResult(request.SessionId, request.Url, "Request timed out");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("Camoufox"))
        {
            throw;
        }
        catch (Exception ex)
        {
            return CreateErrorResult(request.SessionId, request.Url, $"Error: {ex.Message}");
        }
    }

    private async Task<BrowseResult> NavigateOnceAsync(BrowseRequest request, CancellationToken ct)
    {
        if (await ReadNextWindowAsync(request, ct) is { } window)
        {
            return window;
        }

        if (await ReadWhereAnActionLeftItAsync(request, ct) is { } inPlace)
        {
            return await NotingThePersonsTabsAsync(request, inPlace);
        }

        // A random gap before the goto, overlapping the tab's acquisition rather than following it.
        var jitter = Task.Delay(Random.Shared.Next(50, 150), ct);

        var context = await ContextForAsync(request.Person);
        var outcome = await _sessions.BrowseAsync(request.SessionId, request.Url, context,
            async ctx =>
            {
                await jitter;
                return await BrowsePageAsync(request, ctx, ct);
            }, ct);

        return outcome switch
        {
            TabOutcome<BrowseResult>.Ran ran => await NotingThePersonsTabsAsync(request, ran.Result),
            TabOutcome<BrowseResult>.Closed closed => CreateErrorResult(request.SessionId, closed.Url,
                "The page's tab was closed while it was being read. Browse it again."),
            TabOutcome<BrowseResult>.Unresponsive hung => CreateErrorResult(request.SessionId, hung.Url,
                UnresponsiveMessage(hung.Url)) with
            { Failure = BrowseFailure.Unresponsive },
            TabOutcome<BrowseResult>.WithThePerson theirs => CreateErrorResult(request.SessionId, theirs.Url,
                WithThePersonMessage(theirs.Url)) with
            { Failure = BrowseFailure.WithThePerson },
            TabOutcome<BrowseResult>.AcquireExhausted => CreateErrorResult(request.SessionId, request.Url,
                "The session is replacing tabs faster than this browse can hold one. Try again."),
            _ => CreateErrorResult(request.SessionId, request.Url,
                $"Unexpected tab outcome: {outcome.GetType().Name}")
        };
    }

    public async Task<BrowseResult> GetCurrentPageAsync(string sessionId, CancellationToken ct = default)
    {
        try
        {
            // Nothing is judged, so nobody is asked.
            var outcome = await _sessions.OnCurrentTabAsync(sessionId, StampPolicy.None,
                ctx => ReadAsItStandsAsync(
                    new BrowseRequest(SessionId: sessionId, Url: ctx.UrlBefore) { Caller = JudgmentCaller.None }, ctx, ct),
                ct);

            return outcome switch
            {
                TabOutcome<BrowseResult>.Ran ran => ran.Result,
                TabOutcome<BrowseResult>.Closed closed => CreateErrorResult(sessionId, closed.Url,
                    $"That tab has been closed. Browse {closed.Url} again."),
                TabOutcome<BrowseResult>.Unresponsive hung => CreateErrorResult(sessionId, hung.Url,
                    UnresponsiveMessage(hung.Url)) with
                { Failure = BrowseFailure.Unresponsive },
                TabOutcome<BrowseResult>.WithThePerson theirs => CreateErrorResult(sessionId, theirs.Url,
                    WithThePersonMessage(theirs.Url)) with
                { Failure = BrowseFailure.WithThePerson },
                _ => new BrowseResult(sessionId, "", BrowseStatus.SessionNotFound,
                    null, null, 0, false, null, null, null, "No active browser session found")
            };
        }
        catch (Exception ex)
        {
            return CreateErrorResult(sessionId, "", $"Error: {ex.Message}");
        }
    }

    // No navigation, overlay pass or restamp: a later window lists pictures by the refs the load stamped.
    private async Task<BrowseResult> ReadAsItStandsAsync(BrowseRequest request, TabWorkContext ctx, CancellationToken ct) =>
        await ProcessAsItStandsAsync(request, ctx, await PageReads.ContentAsync(ctx.Page, _sessions.Time), ct);

    private static async Task<BrowseResult> ProcessAsItStandsAsync(
        BrowseRequest request, TabWorkContext ctx, string html, CancellationToken ct)
    {
        var processed = await HtmlProcessor.ProcessAsync(request, html, ct, AddressOf(ctx.Page));

        return new BrowseResult(
            SessionId: request.SessionId,
            Url: ctx.Page.Url,
            Status: processed.IsPartial ? BrowseStatus.Partial : BrowseStatus.Success,
            Title: processed.Title,
            Content: processed.Content,
            ContentLength: processed.ContentLength,
            Truncated: processed.Truncated,
            Metadata: processed.Metadata,
            StructuredData: null,
            DismissedModals: null,
            ErrorMessage: processed.ErrorMessage
        )
        {
            ImageCount = processed.ImageCount,
            ImagesBeyondWindow = processed.ImagesBeyondWindow,
            NextOffset = processed.NextOffset
        };
    }

    // Reloading for a later window would apply one render's offsets to another's text. Null (so the browse
    // loads) unless the tab still shows the document its browse marked: a click may move it, address unchanged.
    private async Task<BrowseResult?> ReadNextWindowAsync(BrowseRequest request, CancellationToken ct)
    {
        if (request is not { Offset: > 0, Selector: null, ScrollToLoad: false })
        {
            return null;
        }

        var context = await ContextForAsync(request.Person);
        var outcome = await _sessions.OnUrlAsync(request.SessionId, request.Url, context, StampPolicy.None,
            async ctx =>
            {
                var html = await PageReads.ContentAsync(ctx.Page, _sessions.Time);
                return ReadMarkOf(html) == ctx.Page.Url ? await ProcessAsItStandsAsync(request, ctx, html, ct) : null;
            }, ct);

        return outcome is TabOutcome<BrowseResult?>.Ran ran ? ran.Result : null;
    }

    // A page an action led to has been asked of the site once and read by nobody: loading its address would
    // ask again, and a posted form's answer is not what comes back. Null (so the browse loads) unless an
    // action left the tab at this address and no browse has marked the document standing there — one that
    // sent itself on since the action is still the action's page.
    private async Task<BrowseResult?> ReadWhereAnActionLeftItAsync(BrowseRequest request, CancellationToken ct)
    {
        var context = await ContextForAsync(request.Person);
        var outcome = await _sessions.OnUrlAsync(request.SessionId, request.Url, context,
            StampPolicy.Restamp(RefNamespace.Image),
            async ctx =>
            {
                if (!ctx.LeftByAction || ctx.LeftAt != request.Url)
                {
                    return null;
                }

                var html = await PageReads.ContentAsync(ctx.Page, _sessions.Time);
                if (!ctx.GivenBack && ReadMarkOf(html) == ctx.Page.Url)
                {
                    return null;
                }

                ctx.LeftByAction = false;
                ctx.GivenBack = false;
                return await ReadPageInPlaceAsync(request, ctx, ct);
            }, ct);

        return outcome is TabOutcome<BrowseResult?>.Ran ran ? ran.Result : null;
    }

    // Only an anonymous browse is marked: a sign-in page read beside the person's own logged-in tab was
    // once taken for theirs.
    private async Task<BrowseResult> NotingThePersonsTabsAsync(BrowseRequest request, BrowseResult result)
    {
        if (request.Person is not null)
        {
            return result;
        }

        // Asked for as well as landed on: a sign-in may sit on another site than the page it guards.
        var sites = new[] { request.Url, result.Url }.Select(SiteOf).OfType<string>().ToHashSet();
        var anonymous = await ContextForAsync(null);
        return result with
        {
            SiteOpenAsPerson = _sessions.Get(request.SessionId)?.Tabs.Any(tab =>
                !ReferenceEquals(tab.Context, anonymous)
                && !tab.Page.IsClosed
                && SiteOf(BrowserSessionManager.SafeUrl(tab.Page)) is { } open
                && sites.Contains(open)) is true
        };
    }

    private static string? SiteOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? RegistrableDomain.Of(uri.Host) : null;

    private const string ReadMark = "data-ziggurat-read";

    private static readonly Regex _readMarkPattern =
        new("<html\\b[^>]*\\s" + ReadMark + "=\"([^\"]*)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string? ReadMarkOf(string html) =>
        _readMarkPattern.Match(html) is { Success: true } match
            ? System.Net.WebUtility.HtmlDecode(match.Groups[1].Value)
            : null;

    // A page that hung once tends to hang again: its own script holds its thread.
    private static string WithThePersonMessage(string url) =>
        $"{url} is in the person's hands: they were given a link to it and have not pressed Done. Leave it to them; "
        + "you are woken when they give it back.";

    private static string UnresponsiveMessage(string url) =>
        $"The page at {url} stopped responding, so its tab was closed. Browsing it again is likely "
        + "to hang the same way; prefer another source.";

    internal sealed record NavigationFailure(string Message, BrowseFailure? Kind);

    // Each Gecko code says whether a retry is worth it; the raw call log made the agent re-browse dead URLs.
    // Matched by what the code holds, in order: the first that fits is the answer.
    private static readonly IReadOnlyList<(string[] Codes, NavigationFailure Failure)> _navigationFailures =
    [
        (["NS_ERROR_NET_ERROR_RESPONSE"], new(
            "The site refused the request, which usually means it is blocking automated "
            + "browsers. Retrying will not help; use web_search to find the same "
            + "information on a site that allows it.", BrowseFailure.Blocked)),
        (["NS_ERROR_REDIRECT_LOOP"], new(
            "The site sent the browser round a redirect loop, which usually means it is "
            + "blocking automated browsers or wants a cookie the session does not carry. "
            + "Retrying will not help; try web_search for another source.", BrowseFailure.Blocked)),
        (["NS_ERROR_UNKNOWN_HOST"], new(
            "That domain does not resolve, so the address is wrong or the site no longer "
            + "exists. Check the URL, or use web_search to find the current one.", BrowseFailure.NoSuchSite)),
        (["NS_ERROR_CONNECTION_REFUSED"], new(
            "The server refused the connection, so it is down or not serving this port. "
            + "It may be worth trying again later.", BrowseFailure.Unreachable)),
        (["NS_ERROR_NET_TIMEOUT"], new(
            "The server did not respond in time. It may be slow or temporarily down; "
            + "trying again later may work.", BrowseFailure.Unreachable)),
        (["NS_ERROR_NET_RESET", "NS_ERROR_NET_INTERRUPT", "NS_ERROR_NET_PARTIAL_TRANSFER"], new(
            "The server dropped the connection before the page arrived. It may be overloaded or "
            + "turning the browser away; one more try is worth it.", BrowseFailure.Unreachable)),
        (["NS_BINDING_ABORTED", "NS_ERROR_ABORT"], new(
            "The page load was interrupted before it finished, usually by the site sending the browser "
            + "somewhere else as it loaded. Browsing the address again usually works.", BrowseFailure.Unreachable)),
        (["SEC_ERROR_", "SSL_ERROR_", "MOZILLA_PKIX_ERROR_"], new(
            "The site's certificate is not one the browser trusts (expired, self-signed or issued for "
            + "another name), so it will not open the page. Retrying will not help.", BrowseFailure.Insecure)),
        ([DownloadStarting], new(
            "That address is a file the server hands over for download, not a page, and a browse reads "
            + "pages.", BrowseFailure.NotAPage))
    ];

    private const string DownloadStarting = "Download is starting";

    // The navigation's refusal and the download's own event are two messages, in no promised order.
    private static readonly TimeSpan _downloadEventGrace = TimeSpan.FromSeconds(3);

    internal static NavigationFailure DescribeNavigationError(string playwrightMessage)
    {
        var said = playwrightMessage.Split('\n')[0].Trim();
        return _navigationFailures
                   .Where(known => known.Codes.Any(code => said.Contains(code, StringComparison.Ordinal)))
                   .Select(known => known.Failure)
                   .FirstOrDefault()
               ?? new NavigationFailure($"Browser error: {said}", null);
    }

    private static bool ValidateUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");
    }

    private static BrowseResult CreateErrorResult(string sessionId, string url, string message)
    {
        return new BrowseResult(
            SessionId: sessionId,
            Url: url,
            Status: BrowseStatus.Error,
            Title: null,
            Content: null,
            ContentLength: 0,
            Truncated: false,
            Metadata: null,
            StructuredData: null,
            DismissedModals: null,
            ErrorMessage: message
        );
    }
}
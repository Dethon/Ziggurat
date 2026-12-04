using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.Judgments;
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
            // The WebSocket can drop mid-navigation: reconnect and re-run on a fresh page. Serialized per tab
            // inside, so browses of different URLs run in parallel.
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
            // Still dead after the reconnect and retry: most likely a page that crashes the browser every load.
            return CreateErrorResult(request.SessionId, request.Url,
                "The browser connection dropped while loading the page and could not recover. " +
                "This usually means the page itself crashed the browser; try a different URL or try again later.");
        }
        catch (PlaywrightException ex)
        {
            return CreateErrorResult(request.SessionId, request.Url, DescribeNavigationError(ex.Message));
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

        // A random gap before the goto, run alongside acquiring the tab rather than after it.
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
            TabOutcome<BrowseResult>.Ran ran => ran.Result,
            TabOutcome<BrowseResult>.Closed closed => CreateErrorResult(request.SessionId, closed.Url,
                "The page's tab was closed while it was being read. Browse it again."),
            TabOutcome<BrowseResult>.Unresponsive hung => CreateErrorResult(request.SessionId, hung.Url,
                UnresponsiveMessage(hung.Url)),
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
            // Only the page's content is processed here; nothing is judged, so nobody is asked.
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
                    UnresponsiveMessage(hung.Url)),
                _ => new BrowseResult(sessionId, "", BrowseStatus.SessionNotFound,
                    null, null, 0, false, null, null, null, "No active browser session found")
            };
        }
        catch (Exception ex)
        {
            return CreateErrorResult(sessionId, "", $"Error: {ex.Message}");
        }
    }

    // No navigation, no overlay pass, no restamp: a later window lists its pictures by the refs the load
    // stamped and the first window promised.
    private async Task<BrowseResult> ReadAsItStandsAsync(BrowseRequest request, TabWorkContext ctx, CancellationToken ct) =>
        await ProcessAsItStandsAsync(request, ctx, await PageReads.ContentAsync(ctx.Page, _sessions.Time), ct);

    private static async Task<BrowseResult> ProcessAsItStandsAsync(
        BrowseRequest request, TabWorkContext ctx, string html, CancellationToken ct)
    {
        var processed = await HtmlProcessor.ProcessAsync(request, html, ct);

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

    // A later window of a page a tab already shows: loading it again cost seconds a window and applied one
    // render's offsets to another's text. Null (so the browse loads) when no tab shows it, or the tab no
    // longer shows the document its browse marked (ReadMark), at that address: a click may have moved it
    // with its asked-for address unchanged. A selector or a scroll to load more always loads.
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

    private const string ReadMark = "data-ziggurat-read";

    private static readonly Regex _readMarkPattern =
        new("<html\\b[^>]*\\s" + ReadMark + "=\"([^\"]*)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string? ReadMarkOf(string html) =>
        _readMarkPattern.Match(html) is { Success: true } match
            ? System.Net.WebUtility.HtmlDecode(match.Groups[1].Value)
            : null;

    // A page that hung once tends to hang again: its own script holds its thread.
    private static string UnresponsiveMessage(string url) =>
        $"The page at {url} stopped responding, so its tab was closed. Browsing it again is likely "
        + "to hang the same way; prefer another source.";

    // Gecko's NS_ERROR_* codes, wrapped in a Playwright call log, told the agent nothing about whether a
    // retry was worth it, so it re-browsed URLs that would never load. Each code keeps its own advice.
    internal static string DescribeNavigationError(string playwrightMessage)
    {
        var code = playwrightMessage.Split('\n')[0].Trim();

        if (code.Contains("NS_ERROR_NET_ERROR_RESPONSE", StringComparison.Ordinal))
        {
            return "The site refused the request, which usually means it is blocking automated "
                   + "browsers. Retrying will not help; use web_search to find the same "
                   + "information on a site that allows it.";
        }

        if (code.Contains("NS_ERROR_REDIRECT_LOOP", StringComparison.Ordinal))
        {
            return "The site sent the browser round a redirect loop, which usually means it is "
                   + "blocking automated browsers or wants a cookie the session does not carry. "
                   + "Retrying will not help; try web_search for another source.";
        }

        if (code.Contains("NS_ERROR_UNKNOWN_HOST", StringComparison.Ordinal))
        {
            return "That domain does not resolve, so the address is wrong or the site no longer "
                   + "exists. Check the URL, or use web_search to find the current one.";
        }

        if (code.Contains("NS_ERROR_CONNECTION_REFUSED", StringComparison.Ordinal))
        {
            return "The server refused the connection, so it is down or not serving this port. "
                   + "It may be worth trying again later.";
        }

        if (code.Contains("NS_ERROR_NET_TIMEOUT", StringComparison.Ordinal))
        {
            return "The server did not respond in time. It may be slow or temporarily down; "
                   + "trying again later may work.";
        }

        return $"Browser error: {playwrightMessage}";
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
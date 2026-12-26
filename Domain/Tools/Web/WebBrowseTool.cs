using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Judgments;

namespace Domain.Tools.Web;

public record WebBrowseToolResult(JsonNode Envelope, string? Body, string? Snapshot = null);

public class WebBrowseTool(IWebBrowser browser)
{
    public const string Name = "web_browse";

    // What the tool does and what comes back; which parameter narrows what is on the parameters,
    // and when to reach for each is the web-browsing skill's.
    protected const string Description =
        """
        Navigates to an http or https URL and returns the page as markdown, with its JSON-LD when
        the page has any. Not a file reader: file:// and filesystem paths are refused. The browser
        session persists across calls (cookies, logins), and cookie, age and newsletter popups are
        dismissed on the way in.
        """;

    // The way on from a page that will not open or hung, whichever web tool met it.
    internal const string AnotherSource = "Do not browse it again; use another source.";

    // caller is the turn behind the call, from its `_meta` (BrowseRequest); person is whose own
    // context the tab opens in, already resolved to their account's user id, or null for anonymous.
    protected async Task<WebBrowseToolResult> RunAsync(
        string sessionId,
        JudgmentCaller caller,
        string? person,
        string url,
        string? selector,
        int maxLength,
        int offset,
        bool useReadability,
        bool scrollToLoad,
        int scrollSteps,
        bool snapshot,
        CancellationToken ct)
    {
        maxLength = Math.Clamp(maxLength, 100, 100000);
        offset = Math.Max(0, offset);
        scrollSteps = Math.Clamp(scrollSteps, 1, 10);

        var request = new BrowseRequest(
            SessionId: sessionId,
            Url: url,
            Selector: selector,
            MaxLength: maxLength,
            Offset: offset,
            UseReadability: useReadability,
            ScrollToLoad: scrollToLoad,
            ScrollSteps: scrollSteps)
        {
            Caller = caller,
            Person = person
        };

        var result = await browser.NavigateAsync(request, ct);

        if (result.Status is BrowseStatus.Error or BrowseStatus.SessionNotFound or BrowseStatus.LoginsUnreadable)
        {
            var (code, hint) = result.Status switch
            {
                BrowseStatus.SessionNotFound => (
                    ToolError.Codes.SessionNotFound,
                    "The browser session has expired. Call web_browse again with a fresh sessionId."),
                BrowseStatus.LoginsUnreadable => (
                    ToolError.Codes.UnsupportedOperation,
                    "Tell the person their saved logins cannot be opened on this server until the operator fixes the key; do not browse as them meanwhile."),
                _ => result.Failure switch
                {
                    BrowseFailure.Blocked => (
                        ToolError.Codes.PermissionDenied,
                        "Do not browse it again; find the same information on another site with web_search."),
                    BrowseFailure.WithThePerson => (ToolError.Codes.PermissionDenied, (string?)null),
                    BrowseFailure.NoSuchSite => (
                        ToolError.Codes.NotFound,
                        "Check the address, or find the current one with web_search."),
                    BrowseFailure.Unreachable => (
                        ToolError.Codes.TransientDependency,
                        "The same browse may work in a little while; another source will not wait."),
                    BrowseFailure.Insecure or BrowseFailure.Unresponsive => (
                        ToolError.Codes.UnsupportedOperation, AnotherSource),
                    BrowseFailure.NotAPage => (
                        ToolError.Codes.UnsupportedOperation,
                        result.Downloads.FirstOrDefault(download => download.Path is not null) is { } kept
                            ? $"The file was kept at {kept.Path} for a day: read it there, or copy it to where it should stay."
                            : "Browse the page that links to the file and read what it says of it."),
                    _ => (ToolError.Codes.InternalError, (string?)null)
                }
            };
            var error = ToolError.Create(
                code,
                result.ErrorMessage ?? "Browse failed",
                hint);
            error["sessionId"] = result.SessionId;
            error["url"] = result.Url;
            if (PageDownloads.ToJson(result.Downloads) is { } downloads)
            {
                error["downloads"] = downloads;
            }

            return new WebBrowseToolResult(error, null);
        }

        // The server's own answer comes first: a 404 renders as an empty document and would
        // otherwise be a "success" with no title and no content, which read as an empty page —
        // and a model that had guessed the url went on to guess the next one.
        var envelope = new JsonObject
        {
            ["status"] = result switch
            {
                { Wall: { } wall } => BotWallAdvice.StatusOf(wall),
                { HttpStatus: 404 } => "not_found",
                { HttpStatus: >= 400 } => "http_error",
                { Status: BrowseStatus.CaptchaRequired } => "captcha_required",
                { Status: BrowseStatus.Partial } => "partial",
                _ => "success"
            },
            ["sessionId"] = result.SessionId,
            ["url"] = result.Url,
            ["title"] = result.Title,
            ["contentLength"] = result.ContentLength,
            ["truncated"] = result.Truncated
        };

        // So the transcript shows what was done as the person.
        if (person is not null)
        {
            envelope["asMe"] = true;
        }

        if (result.SiteOpenAsPerson)
        {
            envelope["note"] = "This browse carried nobody's cookies, while this conversation has the "
                               + "site open as the person. A sign-in page here says nothing about "
                               + "their login: to read a page of theirs, browse it with asMe.";
        }

        if (result.HttpStatus is { } httpStatus)
        {
            envelope["httpStatus"] = httpStatus;
        }

        if (result.Wall is { } standing)
        {
            envelope["hint"] = BotWallAdvice.HintOf(standing);
        }
        else if (result.HttpStatus is 404)
        {
            envelope["hint"] = "The server has no page at this url. Do not try another spelling of "
                               + "it: take the link from a page you have read or from a search result.";
        }
        else if (result.HttpStatus is >= 400)
        {
            envelope["hint"] = "The server answered with an error for this url; what loaded, if "
                               + "anything, is its error page and not the content.";
        }

        if (result.ImageCount > 0)
        {
            envelope["imageCount"] = result.ImageCount;
        }

        // Only worth saying when it changes what the model would do next.
        if (result.ImagesBeyondWindow > 0)
        {
            envelope["imagesBeyondWindow"] = result.ImagesBeyondWindow;
        }

        // Truncation backs the cut up — past a partial image entry, or to a newline — so the
        // window ends short of offset + maxLength, and paging by maxLength would skip what the
        // back-up left. The envelope names the exact continuation instead.
        if (result.NextOffset is { } nextOffset)
        {
            envelope["nextOffset"] = nextOffset;
        }

        if (result.Metadata is not null)
        {
            envelope["metadata"] = new JsonObject
            {
                ["description"] = result.Metadata.Description,
                ["author"] = result.Metadata.Author,
                ["datePublished"] = result.Metadata.DatePublished?.ToString("yyyy-MM-dd"),
                ["siteName"] = result.Metadata.SiteName
            };
        }

        if (result.StructuredData is { Count: > 0 })
        {
            var sdArray = new JsonArray();
            foreach (var sd in result.StructuredData)
            {
                sdArray.Add(new JsonObject
                {
                    ["type"] = sd.Type,
                    ["data"] = sd.RawJson
                });
            }
            envelope["structuredData"] = sdArray;
        }

        if (result.DismissedModals is { Count: > 0 })
        {
            var modals = new JsonArray();
            foreach (var m in result.DismissedModals)
            {
                modals.Add(m.Type.ToString());
            }

            envelope["dismissedModals"] = modals;
        }

        if (PageDialogs.ToJson(result.Dialogs) is { } dialogs)
        {
            envelope["dialogs"] = dialogs;
        }

        if (!string.IsNullOrEmpty(result.ErrorMessage))
        {
            envelope["message"] = result.ErrorMessage;
        }

        string? snapshotBody = null;
        if (snapshot && result.Status is BrowseStatus.Success or BrowseStatus.Partial)
        {
            // Named to the page this browse landed on: a parallel browse may have moved the
            // session's current tab, and its refs on this page's text would be the silent
            // wrong-target answer.
            var snapshotResult = await browser.SnapshotAsync(
                new SnapshotRequest(sessionId, selector, ForUrl: result.Url, Person: person), ct);
            if (WebSnapshotTool.RefusalOf(snapshotResult, selector) is { } refused)
            {
                envelope["snapshotError"] = refused["message"]!.GetValue<string>();
            }
            else
            {
                envelope["refCount"] = snapshotResult.RefCount;
                snapshotBody = snapshotResult.Snapshot ?? string.Empty;
                if (snapshotResult.Look is { } look)
                {
                    envelope["lookHint"] = PageLookAdvice.HintOf(look);
                }
            }
        }

        return new WebBrowseToolResult(envelope, result.Content ?? string.Empty, snapshotBody);
    }
}
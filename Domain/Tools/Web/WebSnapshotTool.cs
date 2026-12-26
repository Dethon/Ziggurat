using System.Text.Json.Nodes;
using Domain.Contracts;

namespace Domain.Tools.Web;

public record WebSnapshotToolResult(JsonNode Envelope, string? Body);

public class WebSnapshotTool(IWebBrowser browser)
{
    public const string Name = "web_snapshot";

    protected const string Description =
        """
        Returns the current page's accessibility tree: every element with its state, and a ref
        on each interactive one for web_action.
        """;

    protected async Task<WebSnapshotToolResult> RunAsync(
        string sessionId,
        string? selector,
        string? find,
        string? near,
        CancellationToken ct)
    {
        var request = new SnapshotRequest(sessionId, selector)
        {
            Find = string.IsNullOrWhiteSpace(find) ? null : find.Trim(),
            Near = string.IsNullOrWhiteSpace(near) ? null : near.Trim()
        };
        var result = await browser.SnapshotAsync(request, ct);

        if (RefusalOf(result, selector, near) is { } refused)
        {
            refused["sessionId"] = result.SessionId;
            return new WebSnapshotToolResult(refused, null);
        }

        // An empty scoped snapshot says why, in web_browse's words for the same miss: a model told
        // nothing went on guessing selectors for text a snapshot never lists.
        var (status, body) = result switch
        {
            { SelectorMatches: 0 } => ("partial", $"CSS selector '{selector}' did not match any elements"),
            { SelectorMatches: { } matched, Snapshot: null or "" } => ("success",
                $"CSS selector '{selector}' matched {matched} element{(matched == 1 ? "" : "s")}, but they hold nothing a "
                + "snapshot lists: only text, or nothing visible. Read their text with web_browse and the same selector."),
            { Snapshot: null or "" } when request.Find is { } sought => ("partial",
                $"Nothing a snapshot lists says \"{sought}\". A snapshot holds controls and headings, by the names the "
                + "page gives them; its running text is read with web_browse."),
            _ => ("success", result.Snapshot ?? string.Empty)
        };

        var envelope = new JsonObject
        {
            ["status"] = status,
            ["sessionId"] = result.SessionId,
            ["url"] = result.Url,
            ["refCount"] = result.RefCount
        };
        if (result.Look is { } look)
        {
            envelope["lookHint"] = PageLookAdvice.HintOf(look);
        }

        return new WebSnapshotToolResult(envelope, body);
    }

    // What the browser refused, for whoever asked for the snapshot; null for one it took. The caller's mistake is
    // said as one: a selector is written blind (no markup is ever shown), and one in another tool's dialect once
    // came back as the browser's stack under internal_error.
    internal static JsonObject? RefusalOf(SnapshotResult result, string? selector, string? near = null) =>
        result.Refusal switch
        {
            SnapshotRefusal.InvalidSelector => ToolError.Create(
                ToolError.Codes.InvalidArgument,
                $"'{selector}' is not a CSS selector.",
                hint: "Name what you are looking for with `find` (its words on the page), or the ref it is beside "
                      + "with `near`; neither needs the page's markup."),
            SnapshotRefusal.RefGone => ToolError.Create(
                ToolError.Codes.ElementNotFound,
                result.ErrorMessage ?? $"Ref {near} is not on the page any more.",
                hint: "Take the snapshot without `near` for the page as it is now."),
            SnapshotRefusal.NoSession => ToolError.Create(
                ToolError.Codes.SessionNotFound,
                result.ErrorMessage ?? "No page is open in this conversation's browser.",
                hint: "Call web_browse to open the page first."),
            SnapshotRefusal.TabClosed => ToolError.Create(
                ToolError.Codes.NotFound,
                result.ErrorMessage ?? "That tab has been closed.",
                hint: $"Browse {result.Url} again for fresh refs."),
            SnapshotRefusal.Unresponsive => ToolError.Create(
                ToolError.Codes.UnsupportedOperation,
                result.ErrorMessage ?? "The page stopped responding.",
                hint: WebBrowseTool.AnotherSource),
            SnapshotRefusal.WithThePerson => ToolError.Create(
                ToolError.Codes.PermissionDenied, result.ErrorMessage ?? "The page is in the person's hands."),
            _ when result.ErrorMessage is { } failure => ToolError.Create(ToolError.Codes.InternalError, failure),
            _ => null
        };
}
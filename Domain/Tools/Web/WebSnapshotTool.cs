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
        CancellationToken ct)
    {
        var request = new SnapshotRequest(sessionId, selector);
        var result = await browser.SnapshotAsync(request, ct);

        if (result.ErrorMessage is not null)
        {
            var error = ToolError.Create(
                ToolError.Codes.InternalError,
                result.ErrorMessage);
            error["sessionId"] = result.SessionId;
            return new WebSnapshotToolResult(error, null);
        }

        // An empty scoped snapshot says why, in web_browse's words for the same miss: a model told
        // nothing went on guessing selectors for text a snapshot never lists.
        var (status, body) = result switch
        {
            { SelectorMatches: 0 } => ("partial", $"CSS selector '{selector}' did not match any elements"),
            { SelectorMatches: { } matched, Snapshot: null or "" } => ("success",
                $"CSS selector '{selector}' matched {matched} element{(matched == 1 ? "" : "s")}, but they hold nothing a "
                + "snapshot lists: only text, or nothing visible. Read their text with web_browse and the same selector."),
            _ => ("success", result.Snapshot ?? string.Empty)
        };

        var envelope = new JsonObject
        {
            ["status"] = status,
            ["sessionId"] = result.SessionId,
            ["url"] = result.Url,
            ["refCount"] = result.RefCount
        };

        return new WebSnapshotToolResult(envelope, body);
    }
}
using System.ComponentModel;
using Domain.Contracts;
using Domain.Tools;
using Domain.Tools.Web;
using Infrastructure.Utils;
using Mcp.Hosting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpServerWebSearch.McpTools;

[McpServerToolType]
public class McpWebActionTool(IWebBrowser browser)
    : WebActionTool(browser)
{
    [McpServerTool(Name = Name)]
    [McpMeta(FootprintTemplate.MetaKey, JsonValue = BrowserFootprint.Session)]
    [McpMeta(FileArguments.MetaKey, JsonValue = UploadedFiles)]
    [Description(Description)]
    public async Task<CallToolResult> Run(
        RequestContext<CallToolRequestParams> context,
        [Description("Element ref from a snapshot or a diff. Omit for back, and for press, scroll and wait on the page itself")]
        string? @ref = null,
        [Description("Action to perform on the element")]
        WebActionType action = WebActionType.Click,
        [Description("Value: text to type/fill, option text for select, key name for press (Enter/Tab/Escape/ArrowDown), down/up/top/bottom for scroll, seconds for hold (a click kept down, default 3), words the page must say for wait, the path of the file for upload, on any mount (several, one a line)")]
        string? value = null,
        [Description("Target ref for drag action (drag from ref to endRef)")]
        string? endRef = null,
        [Description("Only on a retry of a click that returned Timeout: skips the visible/stable/enabled/unobscured checks and clicks the ref directly. Never on a first attempt.")]
        bool force = false,
        [Description("Only on a repeat of an action whose answer said the page's question was cancelled: answers OK to the confirm or prompt the action raises (a prompt is given value).")]
        bool acceptDialog = false,
        [Description("Several actions in one call, in order, each {ref, action, value}: a form's fields and its button. In place of ref/action/value. Ends at the first step that fails, navigates or meets a question from the page.")]
        IReadOnlyList<WebActionStep>? steps = null,
        [Description("With y, in place of ref: click, hold, hover or start a drag at this point of the last screenshot, in its pixels, for what a snapshot does not list (a map, a drawing)")]
        int? x = null,
        [Description("See x")]
        int? y = null,
        [Description("With toY: the point a drag ends at, in place of endRef, from ref or from x and y (a map moved, a slider's thumb)")]
        int? toX = null,
        [Description("See toX")]
        int? toY = null,
        [Description("Return a screenshot of the screen as the action left it, for work a snapshot cannot follow (a map, a drawing)")]
        bool screenshot = false,
        CancellationToken ct = default)
    {
        if (!context.TryScope(out var sessionId))
        {
            return ToolResponse.Create(ToolError.Create(
                ToolError.Codes.InvalidArgument,
                "Conversation context is missing from request _meta; cannot scope the browser session."));
        }

        var answer = steps is { Count: > 0 }
            ? await ExecuteStepsAsync(sessionId, steps, ct)
            : ToJson(await ExecuteAsync(sessionId, @ref, action, value, endRef, force, acceptDialog, ct, x, y, toX, toY));
        var seen = screenshot ? await WithScreenshotAsync(sessionId, answer, ct) : new WebActionToolResult(answer, null);
        return seen.Image is { } image ? ToolResponse.Create(seen.Envelope, [image]) : ToolResponse.Create(seen.Envelope);
    }
}
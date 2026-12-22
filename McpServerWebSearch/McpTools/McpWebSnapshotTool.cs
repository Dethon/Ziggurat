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
public class McpWebSnapshotTool(IWebBrowser browser)
    : WebSnapshotTool(browser)
{
    [McpServerTool(Name = Name)]
    [McpMeta(FootprintTemplate.MetaKey, JsonValue = BrowserFootprint.Session)]
    [Description(Description)]
    public async Task<CallToolResult> Run(
        RequestContext<CallToolRequestParams> context,
        [Description("CSS selector to limit snapshot scope (e.g. 'main', '.search-form'). Omit for full page.")]
        string? selector = null,
        [Description("Only the lines saying this (a name, role or state, e.g. 'checkout', 'textbox', 'invalid'), each under the regions it sits in.")]
        string? find = null,
        [Description("Only the region around this ref: the form, dialog, row or list it is in.")]
        string? near = null,
        CancellationToken ct = default)
    {
        if (!context.TryScope(out var sessionId))
        {
            return ToolResponse.Create(ToolError.Create(
                ToolError.Codes.InvalidArgument,
                "Conversation context is missing from request _meta; cannot scope the browser session."));
        }

        var result = await RunAsync(sessionId, selector, find, near, ct);
        return result.Body is null
            ? ToolResponse.Create(result.Envelope)
            : ToolResponse.Create(result.Envelope, result.Body);
    }
}
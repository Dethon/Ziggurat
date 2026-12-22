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
public class McpWebHandoffTool(ILoginHandoffs handoffs)
    : WebHandoffTool(handoffs)
{
    [McpServerTool(Name = Name)]
    [McpMeta(FootprintTemplate.MetaKey, JsonValue = BrowserFootprint.Session)]
    [Description(Description)]
    public async Task<CallToolResult> Run(
        RequestContext<CallToolRequestParams> context,
        [Description("The open page's url, as the last browse or action answered it")]
        string url,
        [Description("What the person is to do there, in a sentence to them, in their language")]
        string what,
        CancellationToken ct = default) =>
        ToolResponse.Create(await RunAsync(
            context.Turn, context.TryScope(out var sessionId) ? sessionId : null, url, what, context.Delegation, ct));
}
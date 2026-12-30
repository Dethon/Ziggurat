using System.ComponentModel;
using System.Text.Json;
using Domain.DTOs.Channel;
using ModelContextProtocol.Server;

namespace McpServerApps.Asks;

// The agent's call of a tool an ask's page carries out, held until the page has (RunningAsks).
[McpServerToolType]
public sealed class CallPageToolTool(RunningAsks asks)
{
    [McpServerTool(Name = ChannelProtocol.CallPageToolTool)]
    [Description("Have the page waiting on a turn carry out a tool it offered")]
    public Task<string> McpRun(
        [Description("Key of the turn whose page offered the tool")] string turnKey,
        [Description("The page's name for the tool")] string tool,
        [Description("The arguments the model wrote")] JsonElement arguments,
        CancellationToken ct) =>
        asks.CallAsync(new CallPageToolParams { TurnKey = turnKey, Tool = tool, Arguments = arguments }, ct);
}
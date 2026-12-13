using System.ComponentModel;
using Domain.Contracts;
using Domain.DTOs.Channel;
using ModelContextProtocol.Server;

namespace McpServerApps.Asks;

// This server's own register_agents, not the shared one: a publish is held to the models an ask's
// turn may be switched to (AskModels), and a household's own box's are among them, which the shared
// tool does not declare and so is never sent.
[McpServerToolType]
public sealed class RegisterAgentsTool(IMutableAgentCatalog catalog)
{
    [McpServerTool(Name = ChannelProtocol.RegisterAgentsTool)]
    [Description("Register the agent catalog (replaces any previously registered set)")]
    public string McpRun(
        [Description("Registered agents")] IReadOnlyList<AgentCatalogEntry> agents,
        [Description("Each household's own Lemonade box's models, by household")]
        IReadOnlyDictionary<string, IReadOnlyList<PatchableModel>>? householdLemonadeModels = null,
        [Description("Whether the deployment has an OpenRouter key of its own")] bool? deploymentPays = null)
    {
        catalog.Replace(agents, householdLemonadeModels, deploymentPays ?? true);
        return $"registered {agents.Count} agents";
    }
}
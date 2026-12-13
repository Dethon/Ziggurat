using System.Net.Sockets;
using Domain.Agents;
using Domain.Apps;
using Domain.Contracts;
using McpServerApps.Store;

namespace McpServerApps.Asks;

// Whether the model a manifest names is one its asks would be answered on. The agent decides that at
// each turn and, patched to a model it does not offer, answers on its own and tells only its log
// (McpAgent.ResolveModelOverride): the builder, who chose the model, is told here instead, of the same
// set — the deployment's patchable models and the household's own box's, by id in any case, as the
// agent registered them, and the building agent's own, which a patch naming it leaves as it is.
public sealed class AskModels(IAgentCatalog registered)
{
    // household: the call's, asked what it pays for its models with, which says which registered ones its
    // asks would be answered on, and who its agents are, since the model may be the building agent's own.
    // One that does not answer leaves a model the agent did not register unchecked, and stops no publish
    // naming a registered one, or none.
    public async Task<AskModel> OfAsync(BuiltApp app, AppManifest manifest, ICallHousehold? household, CancellationToken ct)
    {
        if (manifest.Model is not { } model)
        {
            return AskModel.Offered.Instance;
        }

        // The home always has agents, so none is a server the agent has not yet reached since it started.
        var agents = registered.GetAll();
        if (agents.Count == 0)
        {
            return new AskModel.Unchecked(
                $"the model '{model}' could not be checked just now: the agent has not yet told this server which models "
                + "it may switch to. Publish again in a moment.");
        }

        var offered = (AgentCatalogBuilder.PatchableIn(agents, registered.LemonadeModelsOf(app.HouseholdId)) ?? [])
            .Select(patchable => patchable.Id)
            .ToList();
        string? ownModel = null;
        try
        {
            if (household is not null)
            {
                var names = await household.AgentNamesAsync(ct);
                var access = AgentCatalogBuilder.AccessOf(names, registered.DeploymentPays);
                ownModel = names.Agents.FirstOrDefault(agent => agent.Id == app.BuildingAgent)?.Model is { } own
                    ? access?.InPlaceOf(own, offered) ?? own
                    : null;
                offered = [.. offered.Where(id => access?.Serves(id) != false)];
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or HouseholdConfigRefusedException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            if (offered.Contains(model, StringComparer.OrdinalIgnoreCase))
            {
                return AskModel.Offered.Instance;
            }

            return new AskModel.Unchecked(
                $"the model '{model}' could not be checked just now: it is none of the models {app.BuildingAgent} may switch "
                + $"to{(offered.Count > 0 ? $" ({string.Join(", ", offered)})" : "")}, and whether it is {app.BuildingAgent}'s own could not be read. "
                + "Publish again in a moment.");
        }

        return offered.Contains(model, StringComparer.OrdinalIgnoreCase)
               || string.Equals(model, ownModel, StringComparison.OrdinalIgnoreCase)
            ? AskModel.Offered.Instance
            : new AskModel.NotOffered(
                $"the model '{model}' is not one {app.BuildingAgent} may switch to, so no ask would be answered on it. "
                + (offered.Count > 0 ? $"Name one of {string.Join(", ", offered)}, or leave" : "Leave")
                + $" model out of {AppManifest.FileName} for {app.BuildingAgent}'s own.");
    }
}

// Problem: why a publish naming the model is refused, in words for whoever builds; none where it is offered.
public abstract record AskModel(string? Problem)
{
    public sealed record Offered() : AskModel((string?)null)
    {
        public static readonly Offered Instance = new();
    }

    // Nothing says yet what the agent offers: neither taken unjudged nor called refused.
    public sealed record Unchecked(string Why) : AskModel(Why);

    public sealed record NotOffered(string Why) : AskModel(Why);
}
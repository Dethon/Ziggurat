using Domain.DTOs.Channel;

namespace Domain.Contracts;

public interface IAgentCatalog
{
    IReadOnlyList<AgentCatalogEntry> GetAll();
    AgentCatalogEntry? Get(string agentId);
    bool Exists(string agentId);

    // A household's own Lemonade box's models, as last registered; none for a household with no box.
    IReadOnlyList<PatchableModel> LemonadeModelsOf(string householdId) => [];

    // Whether the deployment has an OpenRouter key of its own, as last registered, which pays for the
    // home's models where the home saved none.
    bool DeploymentPays => true;
}

public interface IMutableAgentCatalog : IAgentCatalog
{
    void Replace(IReadOnlyList<AgentCatalogEntry> agents,
        IReadOnlyDictionary<string, IReadOnlyList<PatchableModel>>? householdLemonadeModels = null,
        bool deploymentPays = true);
}
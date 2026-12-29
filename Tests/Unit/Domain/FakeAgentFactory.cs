using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;

namespace Tests.Unit.Domain;

internal sealed class FakeAgentFactory(DisposableAgent agent) : IAgentFactory
{
    public List<(AgentKey Key, string? AgentId, IToolApprovalHandler ApprovalHandler, string UserId, Account? Account, string? TenantId)> Created { get; } = [];

    // The channel each agent was built for, in the order built.
    public List<string?> Channels { get; } = [];

    // Whether each agent was built to ask its person, in the order built.
    public List<bool> AsksItsPerson { get; } = [];

    // The main chat each agent answers beside, in the order built.
    public List<string?> Beside { get; } = [];

    // What building the agent throws instead, as the real factory does for a household that cannot pay.
    public Exception? Refusal { get; set; }

    public Task<DisposableAgent> CreateAsync(
        AgentKey agentKey, string userId, string? agentId, IToolApprovalHandler approvalHandler, Account? account = null,
        string? tenantId = null, CancellationToken ct = default, string? channelId = null,
        bool asksItsPerson = true, string? besideConversationId = null)
    {
        Created.Add((agentKey, agentId, approvalHandler, userId, account, tenantId));
        Channels.Add(channelId);
        AsksItsPerson.Add(asksItsPerson);
        Beside.Add(besideConversationId);
        return Refusal is null ? Task.FromResult(agent) : Task.FromException<DisposableAgent>(Refusal);
    }

    public DisposableAgent CreateSubAgent(
        SubAgentDefinition definition, IToolApprovalHandler approvalHandler, SpawnContext spawn)
        => throw new NotImplementedException();
}
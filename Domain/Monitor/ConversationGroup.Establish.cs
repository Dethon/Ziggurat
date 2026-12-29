using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Metrics;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// Building the group on its first turn, and rebuilding a stale agent on a later one. Nothing is built
// until a turn runs, so a group of commands alone (a /clear after a restart) mints, dials and reads nothing.
internal sealed partial class ConversationGroup
{
    // Delivery targets come first because they name the turn: the first target's conversation (or the
    // message's own) is what the agent is built for, history restores under, approvals route to and every
    // event is stamped with. A schedule fire delivers into a minted WebChat conversation, so its synthetic
    // id would name a conversation nobody can open. Approvals follow the anchor, not the origin: schedule
    // channels auto-approve silently.
    private async Task<GroupState> EnsureEstablishedAsync(AdmittedTurn x)
    {
        if (_state is not null)
        {
            return _state;
        }

        var tenantId = HouseholdOf(x);
        // Resolving a message delivered elsewhere mints a conversation there, so a removed agent is refused
        // first: its fire once left an empty 'Scheduled task' conversation.
        if (households is not null && x.Message.ReplyTo is { Count: > 0 }
            && await households.GetByIdAsync(x.Message.AgentId ?? "", tenantId, x.Message.Principal?.Account, _groupCt) is null)
        {
            throw new AgentNotFoundException(x.Message.AgentId, tenantId);
        }

        var targets = _shownOn = await targetResolver.ResolveAsync(x.Message, x.Channel, x.Identity, _groupCt);
        var (approvalChannel, deliveryKey) = targets.Count > 0
            ? (targets[0].Channel, new AgentKey(targets[0].ConversationId, x.Message.AgentId))
            : (x.Channel, agentKey);
        var approvals = new ApprovalRelay(
            approvalChannel, channels.Serving(HouseholdChannels.HouseholdOfTurn(x.Message, x.Channel)), logger,
            TimeProvider.System, standing, waivers);
        // Built for the opening turn's channel, whose rules it keeps for the group's life.
        var agent = _agent = await agentFactory.CreateAsync(
            deliveryKey, x.Message.Sender, x.Message.AgentId, approvals, x.Message.Principal?.Account, tenantId, _groupCt,
            x.Channel.ChannelId, asksItsPerson: !x.Channel.AttachOnly, besideConversationId: _sideOf?.ConversationId);
        var thread = await GetOrRestoreThread(agent, deliveryKey);

        // Not awaited here: it overlaps the turn-start announce and recall, and is awaited just before the
        // first run, so it never outlives the agent.
        var warmup = WarmupFor(x.Message, agent, thread);

        return _state = new GroupState(
            x.Message, targets, deliveryKey, agent, thread, warmup, metricsPublisher.ForHousehold(tenantId),
            approvals, tenantId, x.Channel.ChannelId, AsksItsPerson: !x.Channel.AttachOnly);
    }

    // A turn acting for nobody is still its channel's or fire's household: a download notice or a
    // lapsed delegation's fire is answered by that household's agent, never the home's.
    private static string? HouseholdOf(AdmittedTurn x) =>
        x.Identity is { TenantId.Length: > 0 } identity
            ? identity.TenantId
            : HouseholdChannels.HouseholdOfTurn(x.Message, x.Channel);

    // An agent outlives its first turn, so an owner's change (a feature off, instructions, name) would
    // reach only new conversations. A later turn asks first and rebuilds the way the first turn built it;
    // turns run one at a time, so the replaced agent has nothing in flight.
    private async Task<GroupState> RebuildIfStaleAsync(GroupState state)
    {
        if (!await state.Agent.IsStaleAsync(_turnCt))
        {
            return state;
        }

        logger.LogInformation(
            "Agent {AgentId} of conversation {ConversationId} is built again: its household changed it since its last turn",
            agentKey.AgentId, agentKey.ConversationId);
        var stale = state.Agent;
        var anchor = state.AnchorMessage;
        var agent = _agent = await agentFactory.CreateAsync(
            state.DeliveryKey, anchor.Sender, anchor.AgentId, state.Approvals, anchor.Principal?.Account, state.TenantId,
            _groupCt, state.ChannelId, state.AsksItsPerson, _sideOf?.ConversationId);
        await stale.DisposeAsync();
        var thread = await GetOrRestoreThread(agent, state.DeliveryKey);
        _warmupSurfaced = false;
        return _state = state with { Agent = agent, Thread = thread, Warmup = WarmupFor(anchor, agent, thread) };
    }

    // An ask's conversation dials nothing ahead: each ask dials only the servers it declares as it runs.
    private Task WarmupFor(ChannelMessage anchor, DisposableAgent agent, AgentSession thread) =>
        anchor.AppTurn is null ? agent.WarmupSessionAsync(thread, _turnCt) : Task.CompletedTask;

    private ValueTask<AgentSession> GetOrRestoreThread(DisposableAgent agent, AgentKey deliveryKey) =>
        agent.DeserializeSessionAsync(JsonSerializer.SerializeToElement(deliveryKey.ToString()), null, _groupCt);

    // Addressed at this group's own context, so a group failing after a /cancel replaced it under the
    // same key cannot tear its successor down.
    private void CancelOwnContext()
    {
        if (_context is not null)
        {
            threadResolver.Cancel(agentKey, _context);
        }
    }

    // The resolver disposes the live context before deleting persisted state, so a message during a slow
    // delete opens a fresh group. A failed delete then surfaces after the group completed, so it is logged
    // here, the only site that still sees it.
    private async Task ClearThreadAsync()
    {
        try
        {
            await threadResolver.ClearAsync(agentKey);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Wiping persisted thread state failed for conversation {ConversationId} and agent {AgentId}; the cleared history returns on the next message",
                agentKey.ConversationId, agentKey.AgentId);
        }
    }
}
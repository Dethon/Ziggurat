using Accounts.Configuration;
using Accounts.Members;
using Accounts.Tunnels;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Tunnel;

namespace Accounts.Admin;

// Who still needs an agent its owner asks to remove. Each kind of holder is one of these, asked in turn, and
// the first that needs it answers why it stays and what to do first; the next kind joins the list. Nothing a
// holder keeps goes with the agent (user's decision, 2026-11-05).
//
// A holder that could not be asked keeps the agent too, never read as one that needs nothing. What is written
// between the asking and the removal is not seen, for a schedule and a watch alike.
public sealed class AgentHolders(
    HouseholdConfigStore store, MemberStore members, TunnelCredentialStore servers, HouseholdSchedules schedules, RunningAgent running)
{
    private delegate Task<AgentHold?> Holder(LeavingAgent agent, CancellationToken ct);

    private IReadOnlyList<Holder> Holders =>
        [DefaultAsync, SpaceAsync, LastAsync, TelegramBotAsync, SchedulesAsync, GlucoseWatchesAsync, HomeWatchesAsync];

    public async Task<AgentHold?> FirstAsync(LeavingAgent agent, CancellationToken ct)
    {
        foreach (var holder in Holders)
        {
            if (await holder(agent, ct) is { } hold)
            {
                return hold;
            }
        }

        return null;
    }

    // A household always has an agent that answers when nobody named one; and a section with
    // no agent at all is read as the starting templates, which would bring back two agents.
    private static Task<AgentHold?> DefaultAsync(LeavingAgent agent, CancellationToken ct) => Task.FromResult(
        agent.Section.DefaultAgent == agent.Id
            ? new AgentHold($"{agent.Name} answers by default, so it stays: rename it or change its instructions instead.")
            : null);

    // A space opening on an agent the household no longer has would open on whatever came first.
    private async Task<AgentHold?> SpaceAsync(LeavingAgent agent, CancellationToken ct) =>
        (await store.ReadAsync(agent.HouseholdId, HouseholdSections.SpacesSchema, ct))?
        .Spaces.FirstOrDefault(s => s.DefaultAgent == agent.Id) is { } space
            ? new AgentHold($"The {space.Name} space opens on {agent.Name}, so it stays: pick another agent for that space first.")
            : null;

    private static Task<AgentHold?> LastAsync(LeavingAgent agent, CancellationToken ct) => Task.FromResult(
        agent.Section.Agents.Count == 1 ? new AgentHold("A household keeps at least one agent.") : null);

    // A bot bound to it would answer nobody, its id never being another agent's again.
    private async Task<AgentHold?> TelegramBotAsync(LeavingAgent agent, CancellationToken ct)
    {
        try
        {
            return await store.ReadAsync(agent.HouseholdId, HouseholdSections.KeysSchema, ct) is { } keys
                   && keys.TelegramBots.ContainsKey(agent.Id)
                ? new AgentHold(
                    $"The household's Telegram bot answers as {agent.Name}, so it stays: bind the bot to another agent first.")
                : null;
        }
        catch (HouseholdSecretsUnavailableException)
        {
            return new AgentHold(KeysAdmin.SecretsUnavailableMessage, Unknown: true);
        }
    }

    // Its schedules would stay and be refused at every fire, with nobody told.
    private async Task<AgentHold?> SchedulesAsync(LeavingAgent agent, CancellationToken ct) => Running(
        agent, await schedules.CountOfAgentAsync(agent.HouseholdId, agent.Id, ct), "schedule", "schedules",
        "ask it to delete them, or to move them to another agent, first.");

    // As its schedules would. A watch stays on the agent that wrote it, whoever rewrites it, so it is deleted
    // rather than moved; and an owner may be shown none of them, so it is whoever set one up who deletes it.
    //
    // Where Sugary is off, or on for nobody, no watch judges anything and none can be reached to delete it.
    private async Task<AgentHold?> GlucoseWatchesAsync(LeavingAgent agent, CancellationToken ct) =>
        await store.ReadAsync(agent.HouseholdId, HouseholdSections.FeaturesSchema, ct) is { Sugary: true }
        && (await members.ListAsync(agent.HouseholdId, ct)).Any(m => m.UsesSugary)
            ? Running(
                agent, await FiresAsync(agent, ChannelIds.Sugary, ct), "watch on glucose", "watches on glucose",
                "ask whoever set each one up to delete it first, and to have another agent write it again if it is still wanted."
                + " Whoever the members page lets read everyone's Sugary log can delete one for somebody who is gone.")
            : null;

    // Kept in the household's own Home Assistant and read down its tunnel, so a household holding no credential
    // for one keeps none. One not connected cannot say, nor can one from before a watch's agent was listed.
    private async Task<AgentHold?> HomeWatchesAsync(LeavingAgent agent, CancellationToken ct) =>
        (await servers.SetUpServersAsync(agent.HouseholdId, ct)).Contains(HouseholdServerNames.HomeAssistant)
            ? Running(
                agent, await FiresAsync(agent, HouseholdServerNames.HomeAssistant, ct), "watch on the home", "watches on the home",
                "ask it to delete each one first, and another agent to write again any still wanted.",
                " The household's Home Assistant server has to be connected and up to date.")
            : null;

    private async Task<int?> FiresAsync(LeavingAgent agent, string channelId, CancellationToken ct) =>
        (await running.AskAsync<AgentFireCount>(AgentFires.For(agent.HouseholdId, channelId, agent.Id), ct))?.Count;

    private static AgentHold? Running(
        LeavingAgent agent, int? count, string one, string many, string first, string toCheck = "") => count switch
        {
            null => new AgentHold(
                $"{agent.Name} was not removed: whether it still runs {many} could not be checked right now.{toCheck}", Unknown: true),
            0 => null,
            _ => new AgentHold($"{agent.Name} runs {count} {(count == 1 ? one : many)}, so it stays: {first}")
        };
}

// The agent asked to go, of a household's section as it is now, by the name its owner sees.
public sealed record LeavingAgent(string HouseholdId, AgentsSection Section, string Id, string Name);

// Why an agent stays, in words for its owner. Unknown: whether it is still needed could not be asked just now.
public sealed record AgentHold(string Message, bool Unknown = false);
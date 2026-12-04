using System.Net.Sockets;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using Infrastructure.Clients.Apps;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

// The household's agents, spaces and people.
public sealed partial class ChatHub
{
    // On the deployment's models as the agent registered them (AgentCatalogBuilder.ForHousehold).
    public Task<IReadOnlyList<AgentCatalogEntry>> GetAgents() =>
        HouseholdViewAsync(_agents.AgentsAsync, "agents", UnvouchedAgentsError, Context.ConnectionAborted);

    public async Task<bool> ValidateAgent(string agentId) =>
        (await HouseholdAgentsAsync(Context.ConnectionAborted)).Agents.Any(agent => agent.Id == agentId);

    // In the configuration's order, which is the order a person is shown them in.
    public async Task<IReadOnlyList<HouseholdSpace>> GetSpaces() =>
        SpaceListing.Ordered(await HouseholdSpacesAsync(Context.ConnectionAborted));

    // Every place the space switcher offers (SpaceSwitcher): the spaces, app spaces with their app's link,
    // then the person's own apps no space shares. The apps are the apps server's to say, for the
    // connection's session; GetSpaces stays chat spaces alone, for installed clients.
    public async Task<IReadOnlyList<SwitcherEntry>> GetSpacesAndApps([FromServices] IPersonsApps personsApps)
    {
        var ct = Context.ConnectionAborted;
        var spaces = (await HouseholdViewAsync(households.SpacesAsync, "spaces", UnvouchedSpacesError, ct)).Spaces;
        IReadOnlyList<string> shared = [.. spaces.Where(s => s.IsApp).Select(s => s.AppId!)];
        var apps = SignedIn.SessionId is { } session
            ? await personsApps.ListAsync(SignedIn.UserId, session, shared, ct)
            : null;
        return SpaceSwitcher.Entries(spaces, apps);
    }

    public async Task JoinSpace(string spaceSlug)
    {
        if (!SpaceConfig.IsValidSlug(spaceSlug))
        {
            throw new HubException("Invalid space slug");
        }

        var spaces = await HouseholdSpacesAsync(Context.ConnectionAborted);
        if (spaces.All(s => s.Slug != spaceSlug))
        {
            throw new HubException(NoSuchSpace);
        }

        // Removed spaces' topics are listed with the default space, found by what topics are kept under.
        Context.Items[HouseholdSpacesItem] = spaces;
        Context.Items[ListedWithItem] = spaceSlug == SpaceListing.DefaultOf(spaces)
            ? SpaceListing.ListedWith(spaceSlug, spaces, await threadStore.SpacesHoldingTopicsAsync(SignedIn.TenantId))
            : Array.Empty<string>();
        await SwitchSpaceGroupAsync(spaceSlug);
    }

    // Chat spaces alone: an app space holds no topics, and an installed client that knows no app spaces
    // would show one it cannot open.
    private async Task<IReadOnlyList<HouseholdSpace>> HouseholdSpacesAsync(CancellationToken ct) =>
        SpaceListing.ChatSpaces((await HouseholdViewAsync(households.SpacesAsync, "spaces", UnvouchedSpacesError, ct)).Spaces);

    private Task<HouseholdAgentNames> HouseholdAgentsAsync(CancellationToken ct) =>
        HouseholdViewAsync(households.AgentNamesAsync, "agents", UnvouchedAgentsError, ct);

    // Asked with the accounts service's fresh word for the person, not the arrival assertion (ten minutes,
    // while a page stays connected for hours): the household is the one that word names.
    private async Task<T> HouseholdViewAsync<T>(
        Func<string, HouseholdProof, CancellationToken, Task<T>> view, string what, string refusal, CancellationToken ct)
    {
        if (await turns.VouchingAsync(SignedIn.UserId, SignedIn.SessionId, ct) is not Vouched { Account: var vouched })
        {
            throw new HubException(refusal);
        }

        try
        {
            return await view(SignedIn.TenantId, HouseholdProof.OfAssertion(vouched.Assertion), ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or HouseholdConfigRefusedException)
        {
            logger.LogWarning(ex, "Could not read the {What} of household {TenantId}", what, SignedIn.TenantId);
            throw new HubException(refusal);
        }
    }

    // A private topic's news reaches only its owner and whoever sees all (TopicAudience).
    private async Task SwitchSpaceGroupAsync(string spaceSlug)
    {
        if (Context.Items.TryGetValue(SpaceSlugItem, out var previous) && previous is string prevSlug)
        {
            if (prevSlug == spaceSlug)
            {
                return;
            }

            await Task.WhenAll(TopicAudience.GroupsOf(SignedIn, prevSlug)
                .Select(group => Groups.RemoveFromGroupAsync(Context.ConnectionId, group)));
        }

        Context.Items[SpaceSlugItem] = spaceSlug;
        await Task.WhenAll(TopicAudience.GroupsOf(SignedIn, spaceSlug)
            .Select(group => Groups.AddToGroupAsync(Context.ConnectionId, group)));
    }

    // Whom a sees-all reader may narrow their list to; anyone else has nobody to pick, so is told nobody
    // rather than refused.
    public async Task<IReadOnlyList<HouseholdMemberName>> GetHouseholdPeople()
    {
        if (!Viewer.SeesAll)
        {
            return [];
        }

        var people = await HouseholdViewAsync(
            households.MemberNamesAsync, "people", UnvouchedPeopleError, Context.ConnectionAborted);
        return [.. people.People.Where(p => p.UserId != SignedIn.UserId)];
    }
}
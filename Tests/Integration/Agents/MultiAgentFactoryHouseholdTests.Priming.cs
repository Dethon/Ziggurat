using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Skills;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Agents;

// The prompt a satellite's conversation opens with, sent while somebody is still talking, so the provider
// holds it by the time their words arrive.
public sealed partial class MultiAgentFactoryHouseholdTests
{
    // The provider caches by the bytes a request begins with, and finds them by its session: anything the two
    // do not share from there on is paid for, and waited for, twice.
    [Fact]
    public async Task APrimedPrompt_IsTheOneTheNextSpokenTurnOpensWith()
    {
        _households.Add(Household, isHome: false, Settings(), Voz(), ownServers: ["vault"]);
        Connect(true);

        await PrimeAsync();
        await SpokenTurnAsync("Ana");

        var (primed, turn) = (_model.Requests[0].Body, _model.Requests[1].Body);
        Tools(_model.Requests[0]).ShouldContain(tool => tool.EndsWith("__recall"));
        Without(primed, "input", "max_output_tokens").ShouldBe(Without(turn, "input", "max_output_tokens"));
        primed["session_id"].ShouldNotBeNull();
    }

    // Whoever speaks, since nobody knows who will as the satellite wakes: each message says who sent it.
    [Fact]
    public async Task ASpokenTurnsPrompt_IsTheSameWhoeverSpeaks()
    {
        _households.Add(Household, isHome: false, Settings(), Voz());

        await SpokenTurnAsync("Ana");
        await SpokenTurnAsync("Bruno");

        _model.Requests[0].SystemPrompt.ShouldBe(_model.Requests[1].SystemPrompt);
        _model.Requests[0].SystemPrompt!.ShouldNotContain("Conversation created by user");
    }

    [Fact]
    public async Task AWrittenTurnsPrompt_StillNamesWhoOpenedTheConversation()
    {
        _households.Add(Household, isHome: false, Settings(), Voz());

        (await TurnAsync("nabu", Household, channelId: ChannelIds.SignalR)).ShouldContain("Conversation created by user: 'fran'");
    }

    // It is nobody's turn: nothing of it is kept, no judge is asked what it needs, and it runs no call the
    // model answers it with, not even one the agent makes without asking.
    [Fact]
    public async Task APrimedPrompt_LeavesNothingBehind_AndRunsNothing()
    {
        var nabu = new AgentDefinition
        {
            Id = "nabu", Name = "Nabu", Model = "m", McpServerEndpoints = ["vault"], WhitelistPatterns = ["*"],
            SharedRoutingSessionMinutes = 30
        };
        _households.Add(Household, isHome: false, Settings(),
            new AgentsSection { Agents = [new HouseholdAgent { Id = "nabu", Definition = nabu }] }, ownServers: ["vault"]);
        Connect(true);
        _model.Script(FakeOpenRouter.CallingToolNamed("recall", """{"note":"n"}"""));

        await PrimeAsync();

        _model.Requests.ShouldHaveSingleItem().Body["max_output_tokens"]!.GetValue<int>().ShouldBeLessThan(50);
        _threads.Invocations.ShouldBeEmpty();
        _preloader.Invocations.ShouldBeEmpty();
    }

    // It is paid for as any request is, and shown as what it was, not as somebody's; and nobody waited for it,
    // so it is no turn's latency.
    [Fact]
    public async Task APrimedPrompt_IsCountedAsTheHouseholdsOwnSpending()
    {
        _households.Add(Household, isHome: false, Settings(), Voz());

        await PrimeAsync();

        var billed = _published.OfType<TokenUsageEvent>().ShouldHaveSingleItem();
        (billed.Sender, billed.UserId, billed.AgentId, billed.Channel, billed.TenantId)
            .ShouldBe((ServiceSenders.PromptPrime, null, "nabu", ChannelIds.Voice, Household));
        ServiceSenders.IsService(billed.Sender).ShouldBeTrue();
        _published.OfType<LatencyEvent>().ShouldNotContain(
            e => e.Stage == LatencyStage.SessionWarmup || e.Stage == LatencyStage.LlmFirstToken || e.Stage == LatencyStage.LlmTotal);
    }

    // Conversations that each keep a provider session of their own find nothing another one left there.
    [Fact]
    public async Task AnAgentWhoseConversationsShareNoSession_IsNotPrimed()
    {
        _households.Add(Household, isHome: false, Settings(), Jonas());

        await PrimeAsync("jonas");

        _model.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASuspendedHousehold_IsNotPrimed()
    {
        _households.Add(Household, isHome: false, Settings(), Voz(), suspended: true);

        await PrimeAsync();

        _model.Requests.ShouldBeEmpty();
    }

    private Task PrimeAsync(string agentId = "nabu") =>
        Factory().PrimeAsync(agentId, Household, ChannelIds.Voice, asksItsPerson: false, CancellationToken.None);

    // As the conversation group builds and runs a satellite's.
    private async Task SpokenTurnAsync(string speaker)
    {
        await using var agent = await Factory().CreateAsync(
            new AgentKey($"conv-{speaker}", "nabu"), speaker, "nabu", Mock.Of<IToolApprovalHandler>(), tenantId: Household,
            channelId: ChannelIds.Voice, asksItsPerson: false);
        var said = new ChatMessage(ChatRole.User, "What time is it?");
        SkillPreloadPending.Attach(said, Task.FromResult(SkillPreload.NotAsked));
        await agent.RunStreamingAsync([said]).ToListAsync();
    }

    private static string Without(JsonObject body, params string[] names)
    {
        var rest = body.DeepClone().AsObject();
        names.ToList().ForEach(name => rest.Remove(name));
        return rest.ToJsonString();
    }
}
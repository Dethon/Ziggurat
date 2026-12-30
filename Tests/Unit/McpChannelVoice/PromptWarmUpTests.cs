using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Security;
using McpChannelVoice.Services;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

public class PromptWarmUpTests
{
    private readonly PrimedPrompts _prompts = new();
    private readonly FakeAccountResolver _accounts = new();

    private PromptWarmUp WarmUp(string? agentId = null, bool atWake = true) =>
        new(_accounts, _prompts, new VoiceSettings { AgentId = agentId, PrimePromptAtWake = atWake },
            NullLogger<PromptWarmUp>.Instance);

    [Theory]
    [InlineData(null, "")]
    [InlineData("mycroft", "mycroft")]
    public async Task Start_AsksForTheHouseholdsVoiceAgent_AsItsGuest(string? pinned, string asked)
    {
        WarmUp(pinned).Start();

        await Eventually.Until(() => _prompts.Asked.Count == 1, "the prompt is asked for");
        var (agentId, assertion) = _prompts.Asked[0];
        agentId.ShouldBe(asked);
        (await TestAssertions.Verifier().VerifyTurnAsync(assertion, ChannelIds.Voice, CancellationToken.None))
            .ShouldBeOfType<TurnAdmission.Admitted>().Identity.IsGuest.ShouldBeTrue();
    }

    [Fact]
    public async Task Start_WhileTheAccountsServiceIsAway_AsksForNothing_AndTheNextWakeAsks()
    {
        _accounts.Down();
        var warmUp = WarmUp();
        warmUp.Start();
        await Eventually.Until(() => _accounts.Asked.Count == 1, "the guest is asked about");
        await Eventually.Settle();
        _prompts.Asked.ShouldBeEmpty();

        _accounts.Up();
        warmUp.Start();

        await Eventually.Until(() => _prompts.Asked.Count == 1, "the next wake's is asked for");
    }

    [Fact]
    public async Task Start_TurnedOff_AsksForNothing()
    {
        WarmUp(atWake: false).Start();
        await Eventually.Settle();

        _accounts.Asked.ShouldBeEmpty();
        _prompts.Asked.ShouldBeEmpty();
    }
}

// The agent as a prompt's warm-up reaches it.
internal sealed class PrimedPrompts : IAgentPrompts
{
    private readonly List<(string AgentId, string Assertion)> _asked = [];

    public IReadOnlyList<(string AgentId, string Assertion)> Asked
    {
        get
        {
            lock (_asked)
            { return [.. _asked]; }
        }
    }

    public Task PrimeAsync(PromptPrimeRequest request, string assertion, CancellationToken ct)
    {
        lock (_asked)
        { _asked.Add((request.AgentId, assertion)); }
        return Task.CompletedTask;
    }
}
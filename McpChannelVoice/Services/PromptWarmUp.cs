using Domain.Contracts;
using Domain.DTOs.Channel;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services;

// Has the agent's prompt read by its provider while somebody is still talking. It is ~25,000 tokens, and a
// provider that has not read it lately takes about twice as long to say its first word: 900 ms against 450,
// sent a second ahead (2026-12-30). Most commands come hours after the last one.
//
// Asked as the household's guest, since nobody knows yet who is speaking, and the prompt is the same for all.
public sealed class PromptWarmUp(
    IAccountResolver accounts, IAgentPrompts prompts, VoiceSettings settings, ILogger<PromptWarmUp> logger)
{
    private readonly WakeErrand _errand = new(logger, "The agent's prompt could not be primed");

    public void Start()
    {
        if (settings.PrimePromptAtWake)
        {
            _errand.Start(PrimeAsync);
        }
    }

    private async Task PrimeAsync()
    {
        var guest = await accounts.GuestAsync(ChannelIds.Voice, CancellationToken.None);
        await prompts.PrimeAsync(
            new PromptPrimeRequest(settings.AgentId ?? ""), guest.Assertion, CancellationToken.None);
    }
}
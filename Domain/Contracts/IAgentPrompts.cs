using Domain.DTOs.Channel;

namespace Domain.Contracts;

// The agent asked by a voice server to have the prompt of the conversation a wake is about to begin read ahead
// of it, for the household the assertion names. A refusal or an agent that cannot be reached is thrown.
public interface IAgentPrompts
{
    Task PrimeAsync(PromptPrimeRequest request, string assertion, CancellationToken ct);
}
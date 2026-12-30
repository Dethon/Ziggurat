namespace Domain.Contracts;

// Sends the prompt an agent's next conversation on a channel will open with, before there is one, so the
// provider holds it cached by the time the first message is there: at a satellite's wake, seconds ahead of
// the words. Agents whose conversations share no provider session have nothing to find there and are left
// alone, and so is a suspended household.
//
// asksItsPerson is IAgentFactory.CreateAsync's: a tool more or less is another prompt.
public interface IPromptPrimer
{
    Task PrimeAsync(string agentId, string householdId, string channelId, bool asksItsPerson, CancellationToken ct);
}
namespace Domain.DTOs.Channel;

// The agent's internal route a voice server asks as a satellite wakes: have the provider read the prompt the
// conversation about to begin will open with (IPromptPrimer). For the household the accounts service's
// assertion, carried in X-Ziggurat-Assertion, names, as TopicMinting is.
public static class PromptPriming
{
    // Under /internal like the topics, which no proxy route reaches on any host.
    public const string Path = "/internal/primed-prompts";
}

// An empty AgentId is the household's voice agent, as a mint's is.
public sealed record PromptPrimeRequest(string AgentId);
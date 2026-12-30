using System.Net.Http.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Security;

namespace Infrastructure.Clients.Topics;

// The agent's prompt-priming route, over the client its topic minting is asked over: one agent, one way to it.
public sealed class AgentPromptsClient(HttpClient http) : IAgentPrompts
{
    public async Task PrimeAsync(PromptPrimeRequest request, string assertion, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, PromptPriming.Path.TrimStart('/'))
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.TryAddWithoutValidation(ForwardedAccount.AssertionHeader, assertion);
        using var response = await http.SendAsync(message, ct);
        response.EnsureSuccessStatusCode();
    }
}
using Domain.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Infrastructure.Clients.Topics;

// Where a server of the deployment finds the agent's internal routes. No credential here: a mint rests on the
// accounts service's assertion it carries, and a route that asks who is asking takes the server's own.
public record AgentClientConfig
{
    public string BaseUrl { get; init; } = "http://agent:8080";

    // An agent that accepts connections but never answers must not hold whoever waits on it: a mint is asked on
    // the way to a conversation's first turn, at a satellite.
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

public static class AgentClientRegistration
{
    // A named client, so a server that reaches the agent another way — over its tunnel — configures
    // that client's handler and leaves what asks over it as it is.
    public static IServiceCollection AddAgentClient(this IServiceCollection services, AgentClientConfig config)
    {
        services.AddHttpClient(AgentTopicsClient.ClientName, http =>
        {
            http.BaseAddress = new Uri(config.BaseUrl.TrimEnd('/') + "/");
            http.Timeout = config.RequestTimeout;
        });
        return services
            .AddSingleton<ITopicMinter>(sp => new AgentTopicsClient(clientOf(sp)))
            .AddSingleton<IAgentPrompts>(sp => new AgentPromptsClient(clientOf(sp)));

        static HttpClient clientOf(IServiceProvider sp) =>
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(AgentTopicsClient.ClientName);
    }
}
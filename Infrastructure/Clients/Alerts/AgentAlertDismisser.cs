using System.Net.Http.Json;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Domain.Security;
using Infrastructure.Clients.Topics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Alerts;

// The agent's alert dismissal, asked by the server whose credential it is.
public sealed class AgentAlertDismisser(IHttpClientFactory clients, ILogger<AgentAlertDismisser> logger) : IChannelAlertDismisser
{
    public const string ClientName = "agent-alerts";

    public async Task<IReadOnlyList<DismissedAlert>?> DismissAsync(AlertDismissal asked, CancellationToken ct)
    {
        try
        {
            using var response = await clients.CreateClient(ClientName).PostAsJsonAsync(AlertDismissal.Path, asked, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<List<DismissedAlert>>(ct);
        }
        catch (Exception ex) when (
            ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "The agent could not be asked to stop what rings on people's channels");
            return null;
        }
    }
}

public static class AgentAlertDismisserRegistration
{
    // credential is the server's own /mcp one, which the agent holds to dial it.
    public static IServiceCollection AddChannelAlertDismisser(
        this IServiceCollection services, AgentClientConfig config, string credential)
    {
        services.AddHttpClient(AgentAlertDismisser.ClientName, http =>
        {
            http.BaseAddress = new Uri(config.BaseUrl);
            http.Timeout = config.RequestTimeout;
            http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential));
        });
        return services.AddSingleton<IChannelAlertDismisser, AgentAlertDismisser>();
    }
}
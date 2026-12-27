using System.Net.Sockets;
using System.Text.Json;
using Accounts.Internal;
using Accounts.Settings;
using Domain.DTOs.Tunnel;
using Domain.Security;

namespace Accounts.Admin;

// What only the serving agent knows, asked under its /internal, which the proxy never routes. The credential
// is the one the agent presents to this service, CALLERS__agent, which compose feeds the agent API's own
// secret: so no secret exists for this alone.
//
// Null is "could not be asked" — no agent credential configured, the agent down, refusing, or slower than
// AgentListingTimeout — never "nothing".
public sealed class RunningAgent(IHttpClientFactory clients, AccountsSettings settings, ILogger<RunningAgent> logger)
{
    public async Task<T?> AskAsync<T>(string path, CancellationToken ct) where T : class
    {
        if (settings.Callers.GetValueOrDefault(InternalCallers.Agent) is not { Length: > 0 } credential)
        {
            return null;
        }

        using var asking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        asking.CancelAfter(settings.AgentListingTimeout);
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, new Uri(new Uri(settings.AgentUrl.TrimEnd('/') + "/"), path.TrimStart('/')));
            request.Headers.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential));
            using var response = await clients.CreateClient(nameof(RunningAgent)).SendAsync(request, asking.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("The agent refused {Path} ({Status})", path, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<T>(TunnelProtocol.SerializerOptions, asking.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or JsonException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "The agent could not be asked for {Path}", path);
            return null;
        }
    }
}
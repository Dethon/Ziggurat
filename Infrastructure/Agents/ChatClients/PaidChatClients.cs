using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

// One model's OpenRouter client per payer, for the requests no turn makes (SideRequests), made the first time
// that payer asks and kept for the process: each is sent with what the payer pays with (PayerFunds) and counts
// its usage under the payer's household, so a household's extraction and dreaming are its own calls. Every
// client rides the one connection pool, so a payer's first call costs no handshake of its own.
//
// `configured` is what runs in the model's place for a payer that cannot pay for it (ModelAccess), as it is for
// an agent. `reports` is told of a household's own key refused, as a turn's client tells it.
public sealed class PaidChatClients(
    string apiUrl,
    string deploymentKey,
    string model,
    IMetricsPublisher metricsPublisher,
    int? maxContextTokens = null,
    ProviderRouting? providerRouting = null,
    HttpMessageHandler? transportHandler = null,
    ChatGptPlanSessions? plans = null,
    IReadOnlyList<string>? configured = null,
    IHouseholdKeyReports? reports = null,
    TimeSpan? answerWithin = null,
    ILogger<RefusedKeyReportingChatClient>? logger = null)
{
    private readonly ConcurrentDictionary<ModelPayer, Lazy<IChatClient>> _clients = new();

    public IChatClient For(ModelPayer payer) =>
        _clients.GetOrAdd(payer, p => new Lazy<IChatClient>(() => ClientFor(p))).Value;

    private IChatClient ClientFor(ModelPayer payer)
    {
        var funds = PayerFunds.Of(payer, deploymentKey, plans);
        return RefusedKeyReportingChatClient.Around(
            new OpenRouterChatClient(
                apiUrl,
                funds.Key,
                funds.Access.InPlaceOf(model, configured ?? []) ?? model,
                maxContextTokens,
                metricsPublisher.ForHousehold(payer.TenantId),
                providerRouting: providerRouting,
                transportHandler: transportHandler,
                answerWithin: answerWithin,
                chatGptPlan: funds.Plan),
            payer, reports, logger);
    }
}
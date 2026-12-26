using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Metrics;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// Where what a turn's requests cost and cut is told: the deployment's metrics, under the person who asked,
// the agent, the channel and the built app whose ask it was, and the conversation that pays for them
// (ConversationCount).
internal sealed class RequestLedger(
    IMetricsPublisher metrics,
    OpenRouterUsageTap tap,
    ConversationCount? counted,
    ConversationSummaries? summaries,
    ChatMessage? asking,
    string model,
    int? maxContextTokens)
{
    // A side request names whose it is and no sender, which the model would be told.
    private readonly string _sender = asking?.GetSenderId() ?? asking?.GetAccountId() ?? "unknown";
    private readonly string? _account = asking?.GetAccountId();
    private readonly string? _agent = asking?.GetAgentId();
    private readonly string? _channel = asking?.GetConversationContext()?.Origin.ChannelId;
    private readonly string? _app = asking?.GetAppTurn()?.AppId;

    // Each request is billed as it answers. A round of the conversation's own turn says what it reads as
    // from there: what the round read and what it answered, which the next one begins from. Nothing where
    // the reply said no usage.
    public async Task BillAsync(UsageContent? usage, bool round, CancellationToken ct)
    {
        if (usage?.Details is not { } details)
        {
            return;
        }

        var billed = new TokenUsageEvent
        {
            Sender = _sender,
            UserId = _account,
            AgentId = _agent,
            Channel = _channel,
            AppId = _app,
            Model = model,
            InputTokens = (int)(details.InputTokenCount ?? 0),
            OutputTokens = (int)(details.OutputTokenCount ?? 0),
            CachedInputTokens = tap.TakeCachedTokens() ?? ReadCachedInputTokens(details),
            Cost = tap.TakeCost() ?? 0m
        };
        metrics.Publish(billed);
        if (counted is not null)
        {
            var request = new RequestUsage(billed.InputTokens, billed.OutputTokens, billed.CachedInputTokens);
            await counted.Kept.CountAsync(
                counted.Conversation,
                round && counted.OwnRounds
                    ? request with { Context = ReadingAs(request.InputTokens + request.OutputTokens) }
                    : request,
                ct);
        }
    }

    // What the conversation reads as now, where no round follows to say it.
    public async Task ReadsAsAsync(int tokens, CancellationToken ct)
    {
        if (counted is { OwnRounds: true })
        {
            await counted.Kept.ReadsAsAsync(counted.Conversation, ReadingAs(tokens), ct);
        }
    }

    public void Truncated(int dropped, int tokensBefore, int tokensAfter, int? window) =>
        metrics.Publish(new ContextTruncationEvent
        {
            Sender = _sender,
            UserId = _account,
            Model = model,
            DroppedMessages = dropped,
            EstimatedTokensBefore = tokensBefore,
            EstimatedTokensAfter = tokensAfter,
            MaxContextTokens = window ?? 0
        });

    private ContextSize ReadingAs(long tokens) => new((int)tokens, summaries?.AtTokens(model), maxContextTokens);

    // The adapter's own property first: it is all a host whose stream is not tapped (a Lemonade box) has
    // to go by. Then by key name rather than a fixed constant: the provider/SDK spelling of this
    // counter has moved between versions (prompt_tokens_details.cached_tokens ->
    // InputTokenDetails.CachedTokenCount -> UsageDetails.CachedInputTokenCount), and guessing wrong
    // silently reports "no caching" for a model that is in fact caching most of its prompt.
    private static long? ReadCachedInputTokens(UsageDetails details) =>
        details.CachedInputTokenCount
        ?? details.AdditionalCounts?
            .Where(count => count.Key.Contains("cach", StringComparison.OrdinalIgnoreCase))
            .Select(count => (long?)count.Value)
            .FirstOrDefault();
}
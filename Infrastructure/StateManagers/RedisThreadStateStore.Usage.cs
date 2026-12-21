using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// What a conversation's requests cost, one of the keys it owns: a hash, so requests counted at once (a
// conversation's workers run beside each other) each add theirs. Kept as long as the history would be
// from the last request counted, and gone with it when the conversation is deleted or cleared.
public sealed partial class RedisThreadStateStore : IConversationUsages
{
    private const string InputField = "input";
    private const string OutputField = "output";
    private const string CachedField = "cached";
    private const string RequestsField = "requests";
    private const string ContextField = "context";
    private const string SummarisedAtField = "summarisedAt";
    private const string WindowField = "window";

    public static string UsageKey(string historyKey) => $"agent-usage:{Unprefixed(historyKey)}";

    public async Task CountAsync(string history, RequestUsage request, CancellationToken ct)
    {
        var key = UsageKey(history);
        var counted = _db.CreateTransaction();
        _ = counted.HashIncrementAsync(key, InputField, request.InputTokens);
        _ = counted.HashIncrementAsync(key, OutputField, request.OutputTokens);
        _ = counted.HashIncrementAsync(key, RequestsField);
        if (request.CachedInputTokens is { } cached)
        {
            _ = counted.HashIncrementAsync(key, CachedField, cached);
        }

        if (request.Context is { } context)
        {
            ReadAs(counted, key, context);
        }

        _ = counted.KeyExpireAsync(key, _expiration);
        await counted.ExecuteAsync();
    }

    public async Task ReadsAsAsync(string history, ContextSize context, CancellationToken ct)
    {
        var key = UsageKey(history);
        var written = _db.CreateTransaction();
        ReadAs(written, key, context);
        _ = written.KeyExpireAsync(key, _expiration);
        await written.ExecuteAsync();
    }

    // The sizes are the latest model's: one that has none takes the last one's away.
    private static void ReadAs(ITransaction written, string key, ContextSize context)
    {
        (string Field, int? Size)[] sizes = [(SummarisedAtField, context.SummarisedAt), (WindowField, context.Window)];
        _ = written.HashSetAsync(key,
        [
            new HashEntry(ContextField, context.Tokens),
            .. sizes.Where(s => s.Size is not null).Select(s => new HashEntry(s.Field, s.Size!.Value))
        ]);
        if (sizes.Where(s => s.Size is null).Select(s => (RedisValue)s.Field).ToArray() is { Length: > 0 } gone)
        {
            _ = written.HashDeleteAsync(key, gone);
        }
    }

    public async Task<ConversationUsage?> GetUsageAsync(string agentId, long chatId, long threadId)
    {
        var kept = (await _db.HashGetAllAsync(UsageKey(new AgentKey($"{chatId}:{threadId}", agentId).ToString())))
            .ToDictionary(field => field.Name.ToString(), field => (long)field.Value);
        int? size(string field) => kept.TryGetValue(field, out var value) ? (int)value : null;
        return kept.Count == 0
            ? null
            : new ConversationUsage(
                kept.GetValueOrDefault(InputField),
                kept.GetValueOrDefault(OutputField),
                kept.TryGetValue(CachedField, out var cached) ? cached : null,
                (int)kept.GetValueOrDefault(RequestsField),
                size(ContextField),
                size(SummarisedAtField),
                size(WindowField));
    }
}
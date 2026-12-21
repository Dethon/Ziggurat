using System.Text.Json.Serialization;

namespace Domain.DTOs.WebChat;

// What a conversation's model requests have cost so far and what it reads as now, as its page shows it.
// The totals are every request made for it: each round of each turn, the requests its summaries were
// asked of and its workers' own. The context is its own alone, as the latest request counted it: what
// that request read and what it answered, which is what the next one begins from. An edit or a delete
// since is not in it until the next request.
//   CachedInputTokens   the part of InputTokens read from a provider's prompt cache; null while no
//                       request has said anything of caching, which is not "nothing was cached".
//   ContextTokens       null where no request of the conversation's own has been counted yet.
//   SummarisedAtTokens  the size past which the conversation is summarised on the model it last ran
//                       on, and WindowTokens what that model holds; null where there is none or
//                       nobody knows.
public sealed record ConversationUsage(
    long InputTokens,
    long OutputTokens,
    long? CachedInputTokens,
    int Requests,
    int? ContextTokens = null,
    int? SummarisedAtTokens = null,
    int? WindowTokens = null)
{
    // How much of what was sent was read from the cache, 0 to 1; null where nobody said.
    [JsonIgnore]
    public double? CacheHitRate =>
        CachedInputTokens is { } cached && InputTokens > 0 ? Math.Clamp((double)cached / InputTokens, 0, 1) : null;

    // What the context is measured against: where it is summarised, or with no such size what its
    // model holds.
    [JsonIgnore]
    public int? ContextLimit => SummarisedAtTokens ?? WindowTokens;
}
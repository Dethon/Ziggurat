namespace Domain.DTOs;

// One model request as its conversation counts it (IConversationUsages), on the provider's own figures.
// Context is what the conversation reads as once this request has answered; null for a request that is
// no round of the conversation's own turn (a worker's, or the one a summary is asked of), which leaves
// the context as the last round said it.
public sealed record RequestUsage(long InputTokens, long OutputTokens, long? CachedInputTokens, ContextSize? Context = null);

// What a conversation reads as, with the sizes of the model it was counted on: where it is summarised
// and what the model holds, each null where there is none.
public sealed record ContextSize(int Tokens, int? SummarisedAt, int? Window);
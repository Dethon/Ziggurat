using Domain.Conversations;
using Domain.DTOs;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// A conversation as one turn's requests read it: through its summary, with its files put back into it
// (`hydrated`), and cut to what the model holds. `decorated` is the whole of it; `canLookBack`, whether the turn's tools
// reach it as it was (ConversationFileSystem).
internal sealed class SentConversation(
    IReadOnlyList<ChatMessage> decorated,
    int? window,
    int fixedOverhead,
    TokenDensity density,
    Func<IReadOnlyList<ChatMessage>, Task<IReadOnlyList<ChatMessage>>> hydrated,
    bool canLookBack)
{
    public IReadOnlyList<ChatMessage> Decorated => decorated;

    // What the model holds, null where that is not known.
    public int? Window => window;

    public ConversationCompaction? Compaction { get; private set; }

    // What is read of it, before anything is cut.
    public IReadOnlyList<ChatMessage> Whole { get; private set; } = [];

    public IReadOnlyList<ChatMessage> Kept { get; private set; } = [];

    public int Dropped { get; private set; }

    public int TokensBefore { get; private set; }

    public int TokensAfter { get; private set; }

    public bool Overflowed { get; private set; }

    public TokenDensity Density { get; private set; } = density;

    // A conversation that was summarised is read through its summary by every turn after, before
    // anything is put back into it: what the summary covers is fetched for nobody.
    public async Task ReadAsync(IReadOnlyList<ChatMessage> messages, ConversationCompaction? compaction)
    {
        Compaction = compaction;
        Whole = await hydrated(CompactedConversation.AsRead(messages, compaction, canLookBack));
        Fit(window);
    }

    public Task ReadThroughAsync(ConversationCompaction compaction)
    {
        Density = Uncounted;
        return ReadAsync(decorated, compaction);
    }

    // The estimate of what it would read as through a summary, with nothing put back into it.
    public int TokensThrough(ConversationCompaction compaction)
    {
        MessageTruncator.Truncate(
            CompactedConversation.AsRead(decorated, compaction, canLookBack), null,
            out _, out var tokens, out _, out _, fixedOverheadTokens: fixedOverhead, density: Uncounted);
        return tokens;
    }

    public void Recalibrate(long counted) => Density = Density.CountedAs(counted, TokensAfter, Whole, Kept);

    // The net under the calibration: a conversation's first request has nothing to go by but the
    // estimate, and one tool result can outgrow what the last request said. The provider's own
    // count settles the density, its own maximum bounds the window, and what that cuts is sent
    // once. Null where that cuts nothing more — the refusal stands.
    public int? CutTo(ContextOverflow refused)
    {
        Recalibrate(refused.CountedTokens);
        var (bounded, droppedBefore) = (Math.Min(window ?? refused.MaxTokens, refused.MaxTokens), Dropped);
        Fit(bounded);
        return Dropped > droppedBefore ? bounded : null;
    }

    // What to ask a summary of instead of `asked`, refused as longer than the model holds; null where nothing of it
    // can be cut.
    public IReadOnlyList<ChatMessage>? CutTo(ContextOverflow refused, IReadOnlyList<ChatMessage> asked)
    {
        if (ReferenceEquals(asked, Kept))
        {
            return CutTo(refused) is null ? null : Kept;
        }

        // The turns before this one, weighed apart from it.
        var counted = Fitted(asked, null, Density).Tokens;
        var fitted = Fitted(asked, Math.Min(window ?? refused.MaxTokens, refused.MaxTokens),
            Density.CountedAs(refused.CountedTokens, counted, asked, asked));
        return fitted.Dropped > 0 ? fitted.Kept : null;
    }

    private (IReadOnlyList<ChatMessage> Kept, int Dropped, int Tokens) Fitted(
        IReadOnlyList<ChatMessage> messages, int? limit, TokenDensity by)
    {
        var kept = MessageTruncator.Truncate(
            messages, limit, out var dropped, out _, out var tokens, out _, fixedOverheadTokens: fixedOverhead, density: by);
        return (kept, dropped, tokens);
    }

    // What a summary written now, unasked, would be asked of and end on, and the call a reader is
    // shown it on; null where none is due.
    public async Task<UnaskedSummary?> UnaskedSummaryAsync()
    {
        if (CompactedConversation.EndOf(decorated) is { } end)
        {
            return end == Compaction?.AfterCallId
                ? null
                : new UnaskedSummary(Kept, summary => ConversationCompaction.AfterCall(end, summary),
                    CompactedConversation.LastCallOfRound(decorated, end));
        }

        if (CompactedConversation.BeforeTurn(decorated) is not var (through, from))
        {
            return null;
        }

        List<ChatMessage> earlier = [.. decorated.Take(from)];
        if (CompactedConversation.NotYetSummarised(earlier, Compaction) == 0)
        {
            return null;
        }

        // Past the size by this turn's own messages (a long paste, a file) rather than by the turns
        // before, a summary would stand for next to nothing: those must weigh half of what is sent.
        var before = MessageTruncator.Truncate(
            await hydrated(CompactedConversation.AsRead(earlier, Compaction, canLookBack)), window,
            out _, out var weighed, out _, out _, fixedOverheadTokens: fixedOverhead, density: Density);
        return weighed * 2 < TokensBefore
            ? null
            : new UnaskedSummary(before, summary => ConversationCompaction.OfTurn(through, summary), null);
    }

    // Counted for the messages by their place, which a summary moves.
    private TokenDensity Uncounted => new(Density.Latest, []);

    private void Fit(int? limit)
    {
        Kept = MessageTruncator.Truncate(
            Whole, limit,
            out var dropped, out var tokensBefore, out var tokensAfter, out var overflowed,
            fixedOverheadTokens: fixedOverhead, density: Density);
        (Dropped, TokensBefore, TokensAfter, Overflowed) = (dropped, tokensBefore, tokensAfter, overflowed);
    }
}

// A summary due unasked: the request it is asked of, where it ends, and the call a reader is shown
// it on, if any.
internal sealed record UnaskedSummary(
    IReadOnlyList<ChatMessage> Asked, Func<string, ConversationCompaction> EndingWith, string? ShownOn);
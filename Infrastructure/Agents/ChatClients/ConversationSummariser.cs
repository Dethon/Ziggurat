using System.ClientModel;
using System.Net.Sockets;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Exceptions;
using Domain.Prompts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

// Writes a conversation's summary, when the person asks for it (/compact) and unasked once the conversation
// has grown past its model's size. One for a client's life, which is a conversation's: how long to wait
// before the next is its own.
internal sealed class ConversationSummariser(
    ConversationSummaries summaries, OpenRouterRequestOptions shape, int maxRetries, TimeProvider time, ILogger? logger)
{
    // A twentieth of the size: how much more a conversation grows before a summary that did not come
    // is asked for again.
    private const int RetryFraction = 20;

    // Fewer characters than this is no handoff of a conversation that size, whatever it says: the turn
    // it is asked of was told to keep a reply beside its calls to a line or two (persistent.md), and a
    // line or two read in place of hours of work is worse than the window's cut.
    private const int LeastChars = 400;

    // Fewer tokens of conversation than this and a summary saves nothing, and an honest one would be
    // shorter than LeastChars: the person who asks for it (/compact) is told so, and no request made.
    private const int LeastTokens = 1_000;

    // The size the conversation must pass before it is asked for a summary again: after one that did
    // not come, and after one that left it over its size all the same.
    private int _waits;

    // Off for a host that must never be sent a turn twice (Lemonade).
    private bool AsksAgain => maxRetries != 0;

    // The person asked for their conversation's summary themselves, with the turn `askedAs`; `read` is
    // everything before it. Answers what they are told.
    public async Task<string> SummariseAskedAsync(
        ModelRequest request, string askedAs, IReadOnlyList<ChatMessage> read, CancellationToken ct)
    {
        var conversation = request.Conversation;
        if (CompactedConversation.NotYetSummarised(read, conversation.Compaction) == 0)
        {
            return CompactionAnswers.NothingYet;
        }

        if (conversation.Whole.Sum(MessageTruncator.EstimateMessageTokens) < LeastTokens)
        {
            return CompactionAnswers.TooShort;
        }

        var (summary, lacking) = await AskAsync(request, conversation.Kept, personAsked: true, ct);
        if (summary is null)
        {
            logger?.LogWarning(
                "Conversation {Conversation} was not summarised when asked to be: {Why}", summaries.History, lacking);
            return CompactionAnswers.NotSummarised(lacking!);
        }

        // It ends with this turn, the ask and this answer to it: no later turn reads either.
        var kept = ConversationCompaction.OfTurn(askedAs, summary) with
        {
            Marks = CompactedConversation.MarksKept(conversation.Decorated, conversation.Compaction)
        };
        await summaries.Kept.KeepAsync(summaries.History, kept, ct);
        var (before, after) = (conversation.TokensBefore, conversation.TokensThrough(kept));
        _waits = 0;
        // No round follows to say how little the conversation reads as now.
        await request.Ledger.ReadsAsAsync(after, ct);
        request.Ledger.Truncated(read.Count, before, after, conversation.Window);
        logger?.LogInformation(
            "Conversation {Conversation} was summarised when asked to be: {Before} tokens read as {After}",
            summaries.History, before, after);
        return CompactionAnswers.Summarised(before, after);
    }

    // A conversation grown past its model's size is asked for its summary before anything is cut, and
    // carries on from that, at any effort. Where the summary ends is what finds it again
    // (ConversationCompaction), and no end is summarised twice: a turn at work ends it on the round
    // of tools it just finished, and a turn's first request (a conversation that grew there between
    // turns, by talk with no tools or a turn that passed the size in one request) with the turn
    // before, as Codex summarises before a turn. That one holds nothing of this turn, which has no
    // call yet to show it on.
    public async Task SummariseIfDueAsync(ModelRequest request, CancellationToken ct)
    {
        var conversation = request.Conversation;
        var whole = conversation.TokensBefore;
        if (summaries.AtTokens(request.Model) is not { } size
            || whole <= Math.Max(size, _waits)
            || await conversation.UnaskedSummaryAsync() is not { } due)
        {
            return;
        }

        say(new CompactionMark(whole));
        var (summary, lacking) = await AskAsync(request, due.Asked, personAsked: false, ct);
        if (summary is null)
        {
            // The conversation goes whole, and is asked again only once it has grown some more, or
            // every request of the turn would pay for a second one.
            _waits = whole + size / RetryFraction;
            logger?.LogWarning(
                "Conversation {Conversation} was not summarised at {Tokens} tokens: {Why}", summaries.History, whole, lacking);
            say(new CompactionMark(whole, Withdrawn: true));
            return;
        }

        // Kept at once, with where the ones before it were written: it is paid for, whatever
        // becomes of the request that reads it.
        var compaction = due.EndingWith(summary) with
        {
            Marks = CompactedConversation.MarksKept(conversation.Decorated, conversation.Compaction)
        };
        await summaries.Kept.KeepAsync(summaries.History, compaction, ct);
        await conversation.ReadThroughAsync(compaction);
        var after = conversation.TokensBefore;

        // Half the size again from where the summary left it: nothing where that is small, and
        // where what no summary covers is itself over the size, not a summary a round.
        _waits = after + size / 2;

        // And again with its own place, once it is known what it reads as: what a reader is told.
        var written = new CompactionMark(whole, after);
        if (due.ShownOn is { } shownOn)
        {
            var marks = new Dictionary<string, CompactionMark>(compaction.Marks ?? new Dictionary<string, CompactionMark>())
            {
                [shownOn] = written
            };
            await summaries.Kept.KeepAsync(summaries.History, compaction with { Marks = marks }, ct);
        }

        say(written);
        request.Ledger.Truncated(conversation.Decorated.Count - conversation.Whole.Count, whole, after, size);
        logger?.LogInformation(
            "Conversation {Conversation} was summarised: {Before} tokens read as {After}", summaries.History, whole, after);

        // The reply stands still for as long as the summary takes: whoever reads it is told one is
        // being written, and then that it was, or that it did not come (ConversationCompactedContent).
        void say(CompactionMark mark)
        {
            if (due.ShownOn is { } call)
            {
                BesideReplyContent.FeedOf(request.Options)?.Invoke(
                    new AgentResponseUpdate { Contents = [new ConversationCompactedContent(call, mark)] });
            }
        }
    }

    // The conversation's own summary, asked of the model that holds it, and where the provider counts it as longer than
    // that, of what of it fits, as an answer is: the request as it would have
    // gone, so the prompt cached of it is read rather than paid for again, with the ask as its last
    // message and no call allowed. It says why where none came, or none that is one: refused,
    // unreachable, timed out, broken off, cut short, empty or too short.
    //
    // A failure told in the stream is asked about once more, whatever had been said before it: nobody
    // was shown any of it, and a ChatGPT plan that reached its limit there stands aside for OpenRouter
    // from the next call on (ChatGptPlanHandler). So is one whose connection was lost. What was written up to
    // the failure is never a summary. An overload is waited out where the person asked, as an answer's is.
    //
    // Unasked for, a summary is a saving: the turn is never failed for the lack of one, and only its own
    // stop ends it here. Where the person asked (/compact) it is the turn, and an account that cannot
    // pay for it fails that as it would any other, in the words an owner can act on.
    private async Task<(string? Summary, string? Lacking)> AskAsync(
        ModelRequest request, IReadOnlyList<ChatMessage> of, bool personAsked, CancellationToken ct)
    {
        var sent = request.OnTheWire(request.WithNotes(of));
        var asked = request.Options?.Clone() ?? new ChatOptions();
        asked.ToolMode = ChatToolMode.None;
        asked.ResponseFormat = null;
        var overloads = new AnswerSoFar(maxRetries);
        var cut = false;
        try
        {
            for (var ask = 0; ; ask++)
            {
                List<ChatResponseUpdate> updates;
                try
                {
                    updates = await request.Provider.Summaries
                        .GetStreamingResponseAsync(
                            [.. sent, new ChatMessage(ChatRole.User, CompactionPrompt.Ask)],
                            shape.WithExactReasoningEffort(asked, request.Model), ct)
                        .ToListAsync(ct);
                }
                catch (ClientResultException ex) when (
                    !cut && ContextOverflow.TryRead(ex) is { } refused
                    && request.Conversation.CutTo(refused, of) is { } fitting)
                {
                    cut = true;
                    sent = request.OnTheWire(request.WithNotes(fitting));
                    continue;
                }
                catch (IOException) when (AsksAgain && ask == 0 && !ct.IsCancellationRequested)
                {
                    continue;
                }

                var heard = new StreamedAnswer(answered: false);
                updates.ForEach(update => heard.Read(update, time.GetUtcNow()));
                await request.Ledger.BillAsync(heard.Usage, round: false, ct);
                if (heard.Failure is { } failure)
                {
                    if (personAsked && AnswerSoFar.IsOverload(failure.ErrorCode))
                    {
                        if (overloads.WaitAfter(failure, isEmpty: true, asked) is { } wait)
                        {
                            await Task.Delay(wait, time, ct);
                            continue;
                        }
                    }
                    else if (AsksAgain && ask == 0)
                    {
                        continue;
                    }

                    return (null, failure.Message);
                }

                // The start of a handoff, however long: what it had not reached yet would be lost with nothing to say so.
                if (heard.Finish == ChatFinishReason.Length || heard.Finish == ChatFinishReason.ContentFilter)
                {
                    return (null, "the model was cut short before it had written all of it");
                }

                var summary = string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)).Trim();
                return summary.Length >= LeastChars
                    ? (summary, null)
                    : (null, $"the model answered in {summary.Length} characters");
            }
        }
        // The provider's read timeout is a cancellation nobody asked for, and a failure the pipeline
        // tried again comes as all of its tries together.
        catch (Exception ex) when (
            !ct.IsCancellationRequested
            && !(personAsked && ex is TurnRefusedException or ClientResultException { Status: 401 or 402 })
            && ex is ClientResultException or HttpRequestException or SocketException or IOException
                or OperationCanceledException or AggregateException or TurnRefusedException)
        {
            return (null, ex.Message);
        }
    }
}
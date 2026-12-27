using Domain.DTOs;
using Domain.Extensions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// What a turn leaves of its line: what is taken off its end and what goes after, or why nothing does.
public abstract record TurnOutcome;

public sealed record TurnKept(int Drop, IReadOnlyList<ChatMessage> Append) : TurnOutcome;

public sealed record TurnNotKept(string Why) : TurnOutcome;

// One turn against its conversation's line: opened on the line as read and the request it was read for, fed what
// its reply streams, and told how it ended. The request may be the retry of the failed turn the line
// ends on (FailedTurns.RetriedBy), or a reroll: the message the line ends on, carried again under its name.
// It works on copies: the framework writes into the messages it is handed.
//
// retries: false for a request known to say something of its own, whatever the failed turn before it said.
public sealed class TurnOnLine(IReadOnlyList<ChatMessage> line, IReadOnlyList<ChatMessage> request, bool retries = true)
{
    private readonly FailedRetry? _retry = retries ? FailedTurns.RetriedBy(request, line) : null;

    // The name of the person's message a reroll answers again. Never a reply's, which would hide nothing.
    private readonly string? _again =
        line.LastOrDefault() is { } last && last.Role == ChatRole.User && last.GetEntryId() is { } name
        && request.Any(m => m.GetEntryId() == name)
            ? name
            : null;

    private readonly List<AgentResponseUpdate> _streamed = [];

    // The place on the line of the last message the turn read; none where there was none.
    public int? LastRead => line.Count == 0 ? null : line.Count - 1;

    // The line as the model reads it, ahead of the request: no failed turn but the earlier words of the one this
    // retries, which it answers too, and a message rerolled only once, in the request.
    public IReadOnlyList<ChatMessage> AsRead() =>
    [
        .. FailedTurns.LeftOut(_again is null ? line : line.SkipLast(1)),
        .. _retry?.Earlier.Select(FailedTurns.Answered) ?? []
    ];

    public void Stream(AgentResponseUpdate update) => _streamed.Add(update);

    // Added: what the run put after the request that the turn keeps with it (a skill loaded ahead of the answer).
    // Since: the line as it now is, from the last message the turn read (LastRead) on. It changes nothing, so a
    // line that moved on before it was written is answered for again.
    public TurnOutcome End(
        TurnEnding ending, IReadOnlyList<ChatMessage> added, IReadOnlyList<ChatMessage> since, DateTimeOffset at) =>
        ending switch
        {
            TurnEnding.HandedBack => new TurnNotKept("its message was handed back"),
            TurnEnding.Cleared => new TurnNotKept("its conversation was cleared"),
            TurnEnding.Stopped when line.Count > 0 && !Holds(since) => new TurnNotKept("its conversation is gone"),
            TurnEnding.Stopped { Whole: null } => Kept(SaidSoFar(), added, since, at),
            TurnEnding.Stopped { Whole: { } reply } => Kept(Whole(reply), added, since, at),
            TurnEnding.Answered { Reply: var reply } => Kept(Whole(reply), added, since, at),
            // What it said and did before it failed stands, as a stopped turn's does: its tools ran, and the
            // model carries on from them (Continue) rather than run them again. The error alone is failed.
            TurnEnding.Failed { Told: var told } => Kept(
                [.. SaidSoFar(), FailedTurns.Failed(new ChatMessage(ChatRole.Assistant, told))], added, since, at),
            _ => throw new ArgumentOutOfRangeException(nameof(ending), ending, null)
        };

    // Whether the line still holds what the turn read of it, whatever another writer added since: a delete or a
    // clear stops the reply and removes the conversation at once, and a stop kept after that would bring it back.
    private bool Holds(IReadOnlyList<ChatMessage> since) =>
        since.Count > 0 && (line[^1].GetEntryId() is not { } name || since[0].GetEntryId() == name);

    private TurnKept Kept(
        IReadOnlyList<ChatMessage> reply, IReadOnlyList<ChatMessage> added, IReadOnlyList<ChatMessage> since, DateTimeOffset at)
    {
        // Failed with nothing said: the person's messages are the failed turn's too. With something said they
        // were answered as far as it got.
        var failed = reply.Count > 0 && reply.All(m => m.IsFailedTurn());

        // A message rerolled is on the line already. Answered, it stays where it is; failed, it is taken off and
        // kept again marked as the failed turn it was, in its place and under its name. A failed turn retried is
        // taken off whole: the conversation keeps what was said once, as the person's screen does. Neither where
        // another writer added to the line since, whose messages its end now is: there the turn goes after them.
        var asked = failed ? request : request.Where(m => _again is null || m.GetEntryId() != _again);
        var drop = Holds(since) && since.Count == 1
            ? (_retry?.Replaces ?? 0) + (failed && _again is not null ? 1 : 0)
            : 0;
        IEnumerable<ChatMessage> words =
            [.. _retry?.Earlier.Select(FailedTurns.Answered) ?? [], .. asked.Concat(added).Select(m => m.Copied())];

        // Each message of the reply keeps the model its turn ran on, which the turn's message carries.
        var model = request.LastOrDefault(m => m.Role == ChatRole.User)?.GetModel();
        foreach (var message in reply)
        {
            message.SetTimestamp(message.GetTimestamp() ?? at);
            message.SetModel(message.GetModel() ?? model);
        }

        return new TurnKept(drop, Named([.. failed ? words.Select(FailedTurns.Failed) : words, .. reply], drop));
    }

    // Every message kept has a name of its own on the line. A name the line still holds elsewhere is not this
    // message's, and a legacy one is nobody's. A retry keeps the names of the messages it replaces, so whatever
    // was kept under them (the versions of a reroll that failed) is still found by them.
    private IReadOnlyList<ChatMessage> Named(IReadOnlyList<ChatMessage> kept, int drop)
    {
        var held = line.SkipLast(drop).Select(m => m.GetEntryId()).ToHashSet();
        var replaced = new Queue<string>(drop > 0 ? _retry?.Names ?? [] : []);
        foreach (var message in kept.Where(
                     m => m.GetEntryId() is not { } name || HistoryEntries.IsLegacy(name) || held.Contains(name)))
        {
            message.SetEntryId(message.Role == ChatRole.User && replaced.TryDequeue(out var name)
                ? name
                : Guid.NewGuid().ToString("N"));
        }

        return kept;
    }

    // A reply that ended. One that ran out of room to say more was cut off as surely as one the person stopped.
    private IReadOnlyList<ChatMessage> Whole(IReadOnlyList<ChatMessage> reply)
    {
        IReadOnlyList<ChatMessage> kept = [.. WithErrorsBeside(LostThought.LeftOut(reply)).Select(m => m.Copied())];
        if (_streamed.Select(u => (u.RawRepresentation as ChatResponseUpdate)?.FinishReason)
                .LastOrDefault(reason => reason is not null) == ChatFinishReason.Length)
        {
            LastWords(kept)?.MarkInterrupted();
        }

        return kept;
    }

    // What a reply that was cut off had said: its text and every tool call that got its result. Reasoning goes
    // unless it led to a call that is kept, which a provider may refuse without it, and a call with no answer
    // goes too, since no model can continue from it. Its last text is marked interrupted, where the page says the
    // reply was stopped; cut off while it worked, before a word, the last result it got is, or nothing would say
    // the turn can be carried on (Continuation).
    private IReadOnlyList<ChatMessage> SaidSoFar()
    {
        var messages = _streamed.ToAgentResponse().Messages;
        var answered = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Select(r => r.CallId).ToHashSet();
        var kept = WithErrorsBeside(messages.Select(finished).Where(isSaid));
        (LastWords(kept) ?? kept.LastOrDefault())?.MarkInterrupted();
        return LostThought.LeftOut(kept);

        ChatMessage finished(ChatMessage message)
        {
            var copy = message.Copied();
            var left = message.Contents.Where(c => c is not FunctionCallContent call || answered.Contains(call.CallId)).ToList();
            copy.Contents = left.Any(c => c is FunctionCallContent) ? left : [.. left.Where(c => c is not TextReasoningContent)];
            return copy;
        }

        static bool isSaid(ChatMessage message) =>
            message.Contents.Count > 0
            && (message.Role != ChatRole.Assistant || message.Contents.Any(c => c is not TextContent t || t.Text.Length > 0));
    }

    private static ChatMessage? LastWords(IReadOnlyList<ChatMessage> reply) =>
        reply.LastOrDefault(m => m.Role == ChatRole.Assistant && !string.IsNullOrEmpty(m.Text));

    // An error the turn went on past (TemporaryError) comes under a message of its own where the answer it
    // ended had said nothing. Kept as one it would be a message of the reply that nobody is shown, and the
    // reply's last where the turn was stopped there: so it is kept on the message before it, beside the
    // result it came after, or on the next where it is the reply's first. Alone, it is no reply.
    private static IReadOnlyList<ChatMessage> WithErrorsBeside(IEnumerable<ChatMessage> messages)
    {
        List<ChatMessage> beside = [];
        List<AIContent> first = [];

        // A loop: where an error goes depends on what is kept before it.
        foreach (var message in messages)
        {
            if (message.Contents.Count == 0 || message.Contents.Any(c => c is not ErrorContent))
            {
                beside.Add(first.Count == 0 ? message : holding(message, [.. first, .. message.Contents]));
                first.Clear();
            }
            else if (beside is [.., var before])
            {
                beside[^1] = holding(before, [.. before.Contents, .. message.Contents]);
            }
            else
            {
                first.AddRange(message.Contents);
            }
        }

        return beside;

        static ChatMessage holding(ChatMessage message, IList<AIContent> contents)
        {
            var copy = message.Copied();
            copy.Contents = contents;
            return copy;
        }
    }
}
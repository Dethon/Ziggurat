using Domain.DTOs;
using Domain.Extensions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// What a turn leaves of its line: what is taken off its end and what goes after, or why nothing does.
public abstract record TurnOutcome;

public sealed record TurnKept(int Drop, IReadOnlyList<ChatMessage> Append) : TurnOutcome;

public sealed record TurnNotKept(string Why) : TurnOutcome;

// A turn as far as it got. Finished: what it was asked and every round of tools that has all its results, as they
// will be kept. UnderWay: what it has said and called since.
public sealed record TurnSoFar(IReadOnlyList<ChatMessage> Finished, IReadOnlyList<ChatMessage> UnderWay);

// One turn against its conversation's line: opened on the line as read and the request it was read for, fed what
// its reply streams, and told how it ended. The request may say that it retries the failed turn the line
// ends on (FailedTurns.RetriedBy), or be a reroll: the message the line ends on, carried again under its name.
// It works on copies: the framework writes into the messages it is handed. News: what a side chat's turn reads of
// its main chat ahead of its request (SideChatLine.CatchUp), and keeps there.
public sealed class TurnOnLine(
    IReadOnlyList<ChatMessage> line, IReadOnlyList<ChatMessage> request, IReadOnlyList<ChatMessage>? news = null)
{
    private readonly IReadOnlyList<ChatMessage> _news = news ?? [];

    // The request as it stood when the turn began, under the names it is kept by: a side chat that reads the turn as
    // it runs knows its messages again once they are on the line.
    private readonly IReadOnlyList<ChatMessage> _asked = [.. request.Select(WithName)];

    private readonly FailedRetry? _retry = FailedTurns.RetriedBy(request, line);

    // The name of the person's message a reroll answers again. Never a reply's, which would hide nothing.
    private readonly string? _again =
        line.LastOrDefault() is { } last && last.Role == ChatRole.User && last.GetEntryId() is { } name
        && request.Any(m => m.GetEntryId() == name)
            ? name
            : null;

    // Written by the turn as it streams, and read by whoever asks how far it is (SoFar).
    private readonly Lock _telling = new();
    private readonly List<AgentResponseUpdate> _streamed = [];
    private IReadOnlyList<ChatMessage> _added = [];

    // How much of either was told already (TakeProgress).
    private static readonly TimeSpan _toldEvery = TimeSpan.FromSeconds(2);
    private int _streamedTold;
    private bool _addedTold;
    private DateTimeOffset _toldAt;

    // The place on the line of the last message the turn read; none where there was none.
    public int? LastRead => line.Count == 0 ? null : line.Count - 1;

    // Begun again from this on the same line, the turn leaves what it would have. A retry is asked as it came: the
    // message it says again gives it its name (UnderItsName).
    public TurnOpening Opening =>
        new(line.Count, [.. request.Zip(_asked, (m, named) => (m.GetRetryOf() is null ? named : m).Copied())], _news);

    // The line as the model reads it, ahead of the request: no failed turn but the earlier words of the one this
    // retries, which it answers too, and a message rerolled only once, in the request.
    public IReadOnlyList<ChatMessage> AsRead() => [.. BeforeTheTurn(), .. _retry?.Earlier.Select(FailedTurns.Answered) ?? []];

    // The line with the turn on it as far as it got (SoFar), which nobody else holds while it runs.
    public IReadOnlyList<ChatMessage> AsReadSoFar() => [.. BeforeTheTurn(), .. SoFar().Finished];

    private IEnumerable<ChatMessage> BeforeTheTurn() =>
        [.. FailedTurns.LeftOut(_again is null ? line : line.SkipLast(1)), .. _news];

    public void Stream(AgentResponseUpdate update)
    {
        lock (_telling)
        {
            _streamed.Add(update);
        }
    }

    // What was streamed before, by a turn this one stands for (JournaledTurn).
    public void Resume(IReadOnlyList<ChatMessage> said) =>
        new AgentResponse([.. said]).ToAgentResponseUpdates().ToList().ForEach(Stream);

    // What the turn went through since this last told it: at once where a tool's result is the latest of it, which no turn
    // may do again, else every so often, and null in between.
    public TurnProgress? TakeProgress(DateTimeOffset now)
    {
        lock (_telling)
        {
            if (_streamedTold == _streamed.Count
                || (now - _toldAt < _toldEvery && !_streamed[^1].Contents.Any(c => c is FunctionResultContent)))
            {
                return null;
            }

            var said = _streamed.Skip(_streamedTold).ToAgentResponse().Messages;
            var added = _addedTold ? [] : Volatile.Read(ref _added);
            (_streamedTold, _addedTold, _toldAt) = (_streamed.Count, true, now);
            return new TurnProgress(added, [.. said]);
        }
    }

    // What the run put after the request before it asked the model, which is told again as the turn ends (End).
    public void Add(IReadOnlyList<ChatMessage> added) => Volatile.Write(ref _added, [.. added.Select(m => m.Copied())]);

    // For a side chat, which reads the turn as it runs. Asked from another turn's thread.
    public TurnSoFar SoFar()
    {
        List<AgentResponseUpdate> streamed;
        lock (_telling)
        {
            streamed = [.. _streamed];
        }

        var messages = streamed.ToAgentResponse().Messages;
        var finished = FinishedOf(messages);
        var model = ModelOf(_asked);
        var rounds = LostThought.LeftOut(Said(messages.Take(finished)));
        foreach (var message in rounds)
        {
            message.SetModel(message.GetModel() ?? model);
        }

        return new TurnSoFar(
            [
                .. _retry?.Earlier.Select(FailedTurns.Answered) ?? [],
                .. _asked.Concat(Volatile.Read(ref _added)).Select(m => m.Copied()),
                .. rounds
            ],
            [.. messages.Skip(finished)]);
    }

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
        //
        // News goes ahead of the words it was read with, so a message rerolled after some moves behind it. None is kept
        // with a failed turn, which the model never reads: the next turn reads it anew. Nor behind another writer's
        // words, where the message rerolled cannot move.
        var isLast = Holds(since) && since.Count == 1;
        var news = failed || (_again is not null && !isLast) ? [] : _news;
        var moves = _again is not null && (failed || news.Count > 0);
        var drop = isLast ? (_retry?.Replaces ?? 0) + (moves ? 1 : 0) : 0;
        IEnumerable<ChatMessage> asked = (_again, moves) switch
        {
            (null, _) => request.Zip(_asked, (m, named) => UnderItsName(m, named.GetEntryId()!, drop)),
            (_, false) => request.Where(m => m.GetEntryId() != _again).Select(m => m.Copied()),
            _ when failed => request.Select(m => m.Copied()),
            _ => request.Select(m => m.GetEntryId() == _again ? Moved(m) : m.Copied())
        };
        IEnumerable<ChatMessage> words =
            [.. news, .. _retry?.Earlier.Select(FailedTurns.Answered) ?? [], .. asked, .. added.Select(m => m.Copied())];

        // Each message of the reply keeps the model its turn ran on, which the turn's message carries.
        var model = ModelOf(request);
        foreach (var message in reply)
        {
            message.SetTimestamp(message.GetTimestamp() ?? at);
            message.SetModel(message.GetModel() ?? model);
        }

        return new TurnKept(drop, Named([.. failed ? words.Select(FailedTurns.Failed) : words, .. reply], drop));
    }

    private static string? ModelOf(IReadOnlyList<ChatMessage> request) =>
        request.LastOrDefault(m => m.Role == ChatRole.User)?.GetModel();

    private static ChatMessage WithName(ChatMessage message)
    {
        var copy = message.Copied();
        copy.SetEntryId(copy.GetEntryId() ?? Guid.NewGuid().ToString("N"));
        return copy;
    }

    // A message of the request under the name it has had since the turn began, unless it takes a failed one's place.
    // It then keeps that one's name, so whatever was kept under it (the versions of a reroll that failed) is still
    // found by it.
    private ChatMessage UnderItsName(ChatMessage message, string name, int drop)
    {
        var copy = message.Copied();
        copy.SetEntryId(message.GetEntryId()
            ?? (drop > 0 && _retry?.Again is { } failed && FailedTurns.IsAgain(message, failed) ? failed.GetEntryId() : null)
            ?? name);
        return copy;
    }

    // A message rerolled, as the line has it, told what this turn was told of the main chat.
    private ChatMessage Moved(ChatMessage again)
    {
        var copy = line[^1].Copied();
        copy.SetSideChat(again.GetSideChat());
        return copy;
    }

    // Every message kept has a name of its own on the line. A name the line still holds elsewhere is not this
    // message's, and a legacy one is nobody's.
    private IReadOnlyList<ChatMessage> Named(IReadOnlyList<ChatMessage> kept, int drop)
    {
        var held = line.SkipLast(drop).Select(m => m.GetEntryId()).ToHashSet();
        foreach (var message in kept.Where(
                     m => m.GetEntryId() is not { } name || HistoryEntries.IsLegacy(name) || held.Contains(name)))
        {
            message.SetEntryId(Guid.NewGuid().ToString("N"));
        }

        foreach (var message in kept)
        {
            message.SetRetryOf(null);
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
            Continuation.LastWordsOf(kept)?.MarkInterrupted();
        }

        return kept;
    }

    // What a reply that was cut off had said: its text and every tool call that got its result. Reasoning goes
    // unless it led to a call that is kept, which a provider may refuse without it, and a call with no answer
    // goes too, since no model can continue from it. It is marked cut off (Continuation.CutOffMarkOf).
    private IReadOnlyList<ChatMessage> SaidSoFar()
    {
        var kept = Said(_streamed.ToAgentResponse().Messages);
        Continuation.CutOffMarkOf(kept)?.MarkInterrupted();
        return LostThought.LeftOut(kept);
    }

    // How many of a running reply's messages are over: through the last round whose every call has its result.
    private static int FinishedOf(IList<ChatMessage> messages)
    {
        var answered = AnsweredIn(messages);
        return messages.Index().Reverse()
            .Where(x => x.Item.Role == ChatRole.Tool && callsBefore(x.Index).All(call => answered.Contains(call.CallId)))
            .Select(x => x.Index + 1)
            .FirstOrDefault();

        IEnumerable<FunctionCallContent> callsBefore(int at) =>
            messages.Take(at).Reverse().Select(m => m.Contents.OfType<FunctionCallContent>()).FirstOrDefault(calls => calls.Any()) ?? [];
    }

    private static HashSet<string> AnsweredIn(IEnumerable<ChatMessage> messages) =>
        [.. messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId)];

    private static IReadOnlyList<ChatMessage> Said(IEnumerable<ChatMessage> streamed)
    {
        IReadOnlyList<ChatMessage> messages = [.. streamed];
        var answered = AnsweredIn(messages);
        return WithErrorsBeside(messages.Select(finished).Where(isSaid));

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
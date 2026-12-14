using System.Collections.Immutable;
using Domain.DTOs.WebChat;

namespace WebChat.Client.State.Question;

public record ShowQuestion(string TopicId, QuestionAskedMessage Asked) : IAction;

// Answered, here or on another page, or over with its turn: the card goes either way, and what was
// asked and answered stays in the conversation as the call that asked it.
public record QuestionResolved(string QuestionId) : IAction;

// What the hub says a conversation still waits on, which is the whole truth about its cards: anything
// else held for it was answered or ended while this page was away, and a deleted one waits on nothing.
public record TopicQuestionsReconciled(string TopicId, IReadOnlyList<QuestionAskedMessage> StillPending) : IAction;

// Every question the hub says still waits, in every topic this person may see: the whole truth as a
// page connects, replacing whatever it held from before.
public record WaitingQuestionsReconciled(IReadOnlyList<QuestionWaitingNotification> Waiting) : IAction;

public sealed class QuestionStore : IDisposable
{
    private readonly Store<QuestionState> _store;

    public QuestionStore(Dispatcher dispatcher)
    {
        _store = new Store<QuestionState>(QuestionState.Initial);

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public QuestionState State => _store.State;

    public IObservable<QuestionState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    private static QuestionState Reduce(QuestionState state, IAction action) => action switch
    {
        ShowQuestion show => state with { Pending = Queue(state.Pending, show.TopicId, show.Asked) },
        QuestionResolved resolved => state with
        {
            Pending = state.Pending.RemoveAll(p => p.Asked.QuestionId == resolved.QuestionId)
        },
        TopicQuestionsReconciled reconciled => state with { Pending = Reconcile(state.Pending, reconciled) },
        WaitingQuestionsReconciled all => state with
        {
            Pending = all.Waiting.Aggregate(
                ImmutableList<PendingQuestion>.Empty, (queue, waiting) => Queue(queue, waiting.TopicId, waiting.Asked))
        },
        _ => state
    };

    private static ImmutableList<PendingQuestion> Queue(
        ImmutableList<PendingQuestion> pending, string topicId, QuestionAskedMessage asked) =>
        pending.Any(p => p.Asked.QuestionId == asked.QuestionId)
            ? pending
            : pending.Add(new PendingQuestion(topicId, asked));

    private static ImmutableList<PendingQuestion> Reconcile(
        ImmutableList<PendingQuestion> pending, TopicQuestionsReconciled reconciled)
    {
        var still = reconciled.StillPending.Select(q => q.QuestionId).ToHashSet();
        var kept = pending.RemoveAll(p => p.TopicId == reconciled.TopicId && !still.Contains(p.Asked.QuestionId));
        return reconciled.StillPending.Aggregate(kept, (queue, asked) => Queue(queue, reconciled.TopicId, asked));
    }
}
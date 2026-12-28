using System.Collections.Immutable;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Approval;

// The person's switch: this conversation asks them for no approval, or asks again (IApprovalWaivers). With no
// conversation, the next new one, which is begun so.
public record WaiveApprovals(string? TopicId, bool Waived) : IAction;

// What the hub says of the person's waiver in a conversation, asked or told.
public record ApprovalsWaived(string TopicId, bool Waived) : IAction;

public sealed record ApprovalWaiverState(ImmutableHashSet<string> Waived, bool NextWaived)
{
    public static ApprovalWaiverState Initial => new([], false);

    public bool Of(string? topicId) => topicId is null ? NextWaived : Waived.Contains(topicId);
}

// The hub's copy is the truth (ApprovalWaiverEffect); this is what it last said, by topic. The next new
// conversation's is this page's alone and never outlives it: opening another conversation drops it, so one
// waived and not begun is not found waived some other day.
public sealed class ApprovalWaiverStore : IDisposable
{
    private readonly Store<ApprovalWaiverState> _store;

    public ApprovalWaiverStore(Dispatcher dispatcher)
    {
        _store = new Store<ApprovalWaiverState>(ApprovalWaiverState.Initial);
        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public ApprovalWaiverState State => _store.State;

    public IObservable<ApprovalWaiverState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    private static ApprovalWaiverState Reduce(ApprovalWaiverState state, IAction action) => action switch
    {
        WaiveApprovals { TopicId: null } next => state with { NextWaived = next.Waived },
        WaiveApprovals { TopicId: { } topicId } set => state with { Waived = Marked(state.Waived, topicId, set.Waived) },
        ApprovalsWaived said => state with { Waived = Marked(state.Waived, said.TopicId, said.Waived) },
        SelectTopic { TopicId: not null } => state with { NextWaived = false },
        _ => state
    };

    private static ImmutableHashSet<string> Marked(ImmutableHashSet<string> waived, string topicId, bool isWaived) =>
        isWaived ? waived.Add(topicId) : waived.Remove(topicId);
}
using Domain.DTOs.Channel;
using WebChat.Client.Models;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.Messages;

// A person deleting a message and everything after it on the line (HistoryEditEffect).
public record DeleteMessagesFrom(string TopicId, string EntryId) : IAction;

// A person sending their message again in other words, what followed it kept as a version.
public record EditAndRerun(string TopicId, string EntryId, string Text) : IAction;

// A person correcting a message or a reply in place, no turn run, the old line kept as a version.
public record EditMessageInPlace(string TopicId, string EntryId, string Text) : IAction;

// A person asking for the last reply again, on another model when one is named.
public record RerollLastReply(string TopicId, AgentConfigPatch? ConfigPatch = null) : IAction;

// A person going on from one of a reply's own calls: what followed it is kept as a version, and the reply carried on.
public record ContinueFromCall(string TopicId, string EntryId, string CallId) : IAction;

// A person forking a conversation from a message into a new topic of their own.
public record ForkFrom(string TopicId, string EntryId) : IAction;

// A person flipping a slot to another of its versions (HistoryEditEffect).
public record SwitchMessageVersion(string TopicId, string Slot, int Index) : IAction;

// Somebody rewrote a conversation, so a page holding it reads it again (HistoryEditEffect).
public record HistoryChanged(string TopicId, IReadOnlyList<string>? Gone = null) : IAction;

// What a stop cut is kept, which it was not as the reply's stream ended: a page holding it reads what it is named by.
public record StopSettled(string TopicId) : IAction;

public record RetryLastMessage(string TopicId) : IAction;

// Retry on a refusal drawn under the reader's own message with other turns after it: that message sent
// again as a new one.
public record RetryRefused(string TopicId, ChatMessageModel Refused) : IAction;

public record ClearAllMessages : IAction;

public sealed class MessagesStore : IDisposable
{
    private readonly Store<MessagesState> _store;

    public MessagesStore(Dispatcher dispatcher)
    {
        _store = new Store<MessagesState>(MessagesState.Initial);

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public MessagesState State => _store.State;

    public IObservable<MessagesState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    private static MessagesState Reduce(MessagesState state, IAction action) => action switch
    {
        ConversationArrival arrival => state.Take(arrival),
        LastVisitRestored { Open: { } open } => state.Take(new ConversationRestored(open.TopicId, open.Messages)),
        ClearAllMessages => state.Clear(),
        _ => state
    };
}
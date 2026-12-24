using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using WebChat.Client.Models;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.Messages;

public record MessagesLoaded(string TopicId, IReadOnlyList<ChatMessageModel> Messages) : IAction;

public record AddMessage(string TopicId, ChatMessageModel Message, string? StreamMessageId = null) : IAction;

// A message drawn right under the person's own message the page sent with that correlation id, or at the
// end when the page shows none: a refusal read off a send's own wire is that send's, and another member's
// turn may have been drawn after it meanwhile.
public record AddMessageUnder(string TopicId, string CorrelationId, ChatMessageModel Message) : IAction;

public record UpdateMessage(string TopicId, string MessageId, ChatMessageModel Message) : IAction;

public record ClearMessages(string TopicId) : IAction;

// A person deleting a message and everything after it on the line (HistoryEditEffect).
public record DeleteMessagesFrom(string TopicId, string EntryId) : IAction;

// A person sending their message again in other words, what followed it kept as a version.
public record EditAndRerun(string TopicId, string EntryId, string Text) : IAction;

// A person correcting a message or a reply in place, no turn run, the old line kept as a version.
public record EditMessageInPlace(string TopicId, string EntryId, string Text) : IAction;

// A person asking for the last reply again, on another model when one is named.
public record RerollLastReply(string TopicId, AgentConfigPatch? ConfigPatch = null) : IAction;

// A person forking a conversation from a message into a new topic of their own.
public record ForkFrom(string TopicId, string EntryId) : IAction;

// A person flipping a slot to another of its versions (HistoryEditEffect).
public record SwitchMessageVersion(string TopicId, string Slot, int Index) : IAction;

// Somebody rewrote a conversation, so a page holding it reads it again (HistoryEditEffect).
public record HistoryChanged(string TopicId) : IAction;

// The history read once a streamed turn was stored, naming the bubbles the stream drew — and, read at
// the state's Revision with nothing taken away since, putting in the turns no wire brought here.
public record EntryIdsLearned(string TopicId, IReadOnlyList<ChatHistoryMessage> History, long? Revision = null) : IAction;

// A reply's group opened whose steps the page holds the outline of alone (ReplyStepsEffect).
public record StepsWanted(string TopicId, IReadOnlyList<string> EntryIds) : IAction;

// What the hub answered for the messages asked about: one it gave nothing for could not be read.
public record StepsRead(string TopicId, IReadOnlyList<string> Asked, IReadOnlyList<EntrySteps> Steps) : IAction;

public record RemoveTrailingErrors(string TopicId) : IAction;

// The person's own messages this page drew as sent, by the correlation ids the page sent them with, that
// the hub never took after all: handed back to the composer by a stop, or refused as they were queued.
public record TakeOffSentMessages(string TopicId, IReadOnlyList<string> CorrelationIds) : IAction;

// The message a retry sends again, taken back so the retry stands in its place.
public record RemoveLastMessage(string TopicId) : IAction;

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

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, ReduceAndCount));
    }

    public MessagesState State => _store.State;

    public IObservable<MessagesState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    // A reply a missed turn brought in is finalized like any drawn one, so a late chunk of it updates
    // that bubble rather than drawing another.
    private static MessagesState Learned(MessagesState state, string topicId, IReadOnlyList<ChatMessageModel> messages) =>
        state with
        {
            MessagesByTopic = state.MessagesByTopic.With(topicId, messages),
            FinalizedMessageIdsByTopic = state.FinalizedMessageIdsByTopic.With(
                topicId,
                (IReadOnlySet<string>)(state.FinalizedMessageIdsByTopic.GetValueOrDefault(topicId) ?? new HashSet<string>())
                    .Concat(messages.Select(m => m.MessageId).OfType<string>())
                    .ToHashSet())
        };

    // Finalized as a loaded history is, so a chunk of a reply still running updates the bubble kept of
    // it instead of drawing a second.
    private static MessagesState Restored(MessagesState state, string topicId, IReadOnlyList<ChatMessageModel> messages) =>
        Learned(state, topicId, messages) with
        {
            RestoredTopics = new HashSet<string>(state.RestoredTopics) { topicId }
        };

    private static IReadOnlySet<string> WithoutTopic(IReadOnlySet<string> topics, string topicId) =>
        topics.Contains(topicId) ? topics.Where(t => t != topicId).ToHashSet() : topics;

    private static MessagesState ReduceAndCount(MessagesState state, IAction action)
    {
        var next = Reduce(state, action);
        return action is MessagesLoaded or RemoveTrailingErrors or TakeOffSentMessages or RemoveLastMessage
                   or ClearMessages or ClearAllMessages && !ReferenceEquals(next, state)
            ? next with { Revision = state.Revision + 1 }
            : next;
    }

    private static MessagesState Reduce(MessagesState state, IAction action) => action switch
    {
        LastVisitRestored { Open: { } open } when !state.MessagesByTopic.ContainsKey(open.TopicId) =>
            Restored(state, open.TopicId, open.Messages),

        ConversationRestored a when !state.MessagesByTopic.ContainsKey(a.TopicId) =>
            Restored(state, a.TopicId, a.Messages),

        MessagesLoaded a => state with
        {
            RestoredTopics = WithoutTopic(state.RestoredTopics, a.TopicId),
            MessagesByTopic = state.MessagesByTopic.With(a.TopicId, a.Messages),
            LoadedTopics = new HashSet<string>(state.LoadedTopics) { a.TopicId },
            FinalizedMessageIdsByTopic = state.FinalizedMessageIdsByTopic.With(
                a.TopicId,
                (IReadOnlySet<string>)a.Messages
                    .Select(m => m.MessageId)
                    .Where(id => id is not null)
                    .ToHashSet()!)
        },

        AddMessage a => AddMessageWithDedup(state, a.TopicId, a.Message, a.StreamMessageId),

        AddMessageUnder a => AddMessageUnderSent(state, a),

        UpdateMessage a => state with
        {
            MessagesByTopic = UpdateMessageInTopic(state.MessagesByTopic, a.TopicId, a.MessageId, a.Message)
        },

        RemoveTrailingErrors a when state.MessagesByTopic.TryGetValue(a.TopicId, out var msgs) =>
            state with
            {
                MessagesByTopic = state.MessagesByTopic.With(
                    a.TopicId, msgs.Reverse().SkipWhile(m => m.IsError).Reverse().ToList())
            },

        RemoveTrailingErrors => state,

        TakeOffSentMessages a when state.MessagesByTopic.TryGetValue(a.TopicId, out var msgs) => state with
        {
            MessagesByTopic = state.MessagesByTopic.With(a.TopicId, (IReadOnlyList<ChatMessageModel>)msgs
                .Where(m => m.Role != "user" || m.CorrelationId is null || !a.CorrelationIds.Contains(m.CorrelationId))
                .ToList())
        },

        TakeOffSentMessages => state,

        RemoveLastMessage a when state.MessagesByTopic.TryGetValue(a.TopicId, out var msgs) && msgs.Count > 0 =>
            state with { MessagesByTopic = state.MessagesByTopic.With(a.TopicId, msgs.Take(msgs.Count - 1).ToList()) },

        RemoveLastMessage => state,

        ClearMessages a => state with
        {
            RestoredTopics = WithoutTopic(state.RestoredTopics, a.TopicId),
            MessagesByTopic = state.MessagesByTopic.Without(a.TopicId),
            LoadedTopics = new HashSet<string>(state.LoadedTopics.Where(t => t != a.TopicId)),
            FinalizedMessageIdsByTopic = state.FinalizedMessageIdsByTopic.Without(a.TopicId)
        },

        EntryIdsLearned a when state.MessagesByTopic.TryGetValue(a.TopicId, out var msgs) => Learned(
            state, a.TopicId,
            a.Revision == state.Revision
                ? EntryIdNaming.WithMissedTurns(EntryIdNaming.Apply(msgs, a.History), a.History)
                : EntryIdNaming.Apply(msgs, a.History)),

        EntryIdsLearned => state,

        StepsWanted a => WithOutlined(state, a.TopicId, a.EntryIds, m => m.StepsUnread ? m with { StepsUnread = false } : m),

        StepsRead a => WithOutlined(state, a.TopicId, a.Asked, m => a.Steps.FirstOrDefault(s => s.EntryId == m.EntryId) is { } read
            ? m with { Steps = read.Steps, StepsAfter = read.StepsAfter, StepsOutlined = false, StepsUnread = false }
            : m with { StepsUnread = true }),

        ClearAllMessages => MessagesState.Initial,

        _ => state
    };

    // The messages named that are still outlined; the state as it was when none of them changes, since a group
    // waiting for its steps asks at every draw.
    private static MessagesState WithOutlined(
        MessagesState state, string topicId, IReadOnlyList<string> entryIds, Func<ChatMessageModel, ChatMessageModel> change)
    {
        var shown = state.MessagesByTopic.GetValueOrDefault(topicId, []);
        var changed = shown
            .Select(m => m is { StepsOutlined: true, EntryId: { } id } && entryIds.Contains(id) ? change(m) : m)
            .ToList();
        return changed.Zip(shown).All(pair => ReferenceEquals(pair.First, pair.Second))
            ? state
            : state with { MessagesByTopic = state.MessagesByTopic.With(topicId, (IReadOnlyList<ChatMessageModel>)changed) };
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<ChatMessageModel>> UpdateMessageInTopic(
        IReadOnlyDictionary<string, IReadOnlyList<ChatMessageModel>> messagesByTopic,
        string topicId,
        string messageId,
        ChatMessageModel updatedMessage)
    {
        if (!messagesByTopic.TryGetValue(topicId, out var messages))
        {
            return messagesByTopic;
        }

        var updated = messages
            .Select(m => m.MessageId == messageId ? updatedMessage : m)
            .ToList();

        if (updated.SequenceEqual(messages))
        {
            return messagesByTopic;
        }

        return messagesByTopic.With(topicId, (IReadOnlyList<ChatMessageModel>)updated);
    }

    private static MessagesState AddMessageUnderSent(MessagesState state, AddMessageUnder a)
    {
        var shown = state.MessagesByTopic.GetValueOrDefault(a.TopicId, []).ToList();
        var sent = shown.FindLastIndex(m => m.CorrelationId == a.CorrelationId);
        return sent < 0
            ? AddMessageWithDedup(state, a.TopicId, a.Message, null)
            : state with
            {
                MessagesByTopic = state.MessagesByTopic.With(
                    a.TopicId, [.. shown.Take(sent + 1), a.Message, .. shown.Skip(sent + 1)])
            };
    }

    private static MessagesState AddMessageWithDedup(
        MessagesState state,
        string topicId,
        ChatMessageModel message,
        string? streamMessageId)
    {
        var existingMessages = state.MessagesByTopic.GetValueOrDefault(topicId, []);
        var finalizedIds = state.FinalizedMessageIdsByTopic.GetValueOrDefault(topicId)
                           ?? new HashSet<string>();

        // If a stream message ID is provided, check if it's already been finalized
        // This prevents duplicates from race conditions between HandleUserMessage
        // and StreamingService both trying to add the same assistant message
        if (!string.IsNullOrEmpty(streamMessageId) && finalizedIds.Contains(streamMessageId))
        {
            return state;
        }

        var newFinalizedIds = finalizedIds;
        if (!string.IsNullOrEmpty(streamMessageId))
        {
            newFinalizedIds = new HashSet<string>(finalizedIds) { streamMessageId };
        }

        return state with
        {
            MessagesByTopic = state.MessagesByTopic.With(
                topicId, (IReadOnlyList<ChatMessageModel>)existingMessages.Append(message).ToList()),
            FinalizedMessageIdsByTopic = state.FinalizedMessageIdsByTopic.With(topicId, newFinalizedIds)
        };
    }
}
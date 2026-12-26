using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.State.Messages;

// What can reach the page of one conversation, from the hub, from this device or from the person. Each says
// what arrived and never how it goes in: which message it is, where it goes and whether it replaces what the
// page shows or goes on from it are PageConversation's to decide.
public abstract record ConversationArrival(string TopicId) : IAction;

// The conversation as the hub keeps it, read whole.
public sealed record MessagesLoaded(string TopicId, IReadOnlyList<ChatMessageModel> Messages) : ConversationArrival(TopicId);

// A conversation opened before the hub could be asked for it, drawn as this device last kept it.
public sealed record ConversationRestored(string TopicId, IReadOnlyList<ChatMessageModel> Messages) : ConversationArrival(TopicId);

public sealed record AddMessage(string TopicId, ChatMessageModel Message, string? StreamMessageId = null) : ConversationArrival(TopicId);

// A message drawn right under the person's own message the page sent with that correlation id, or at the
// end when the page shows none: a refusal read off a send's own wire is that send's, and another member's
// turn may have been drawn after it meanwhile.
public sealed record AddMessageUnder(string TopicId, string CorrelationId, ChatMessageModel Message) : ConversationArrival(TopicId);

public sealed record UpdateMessage(string TopicId, string MessageId, ChatMessageModel Message) : ConversationArrival(TopicId);

// The history read once a streamed turn was stored, naming the messages the stream drew. Revision: the
// conversation's as the read was asked for; with nothing taken away since, the turns no wire brought here
// go in as well.
public sealed record EntryIdsLearned(string TopicId, IReadOnlyList<ChatHistoryMessage> History, long? Revision = null)
    : ConversationArrival(TopicId);

// A reply's group opened whose steps the page holds the outline of alone (ReplyStepsEffect).
public sealed record StepsWanted(string TopicId, IReadOnlyList<string> EntryIds) : ConversationArrival(TopicId);

// What the hub answered for the messages asked about: one it gave nothing for could not be read.
public sealed record StepsRead(string TopicId, IReadOnlyList<string> Asked, IReadOnlyList<EntrySteps> Steps)
    : ConversationArrival(TopicId);

// The person's own messages this page drew as sent, by the correlation ids the page sent them with, that
// the hub never took after all: handed back to the composer by a stop, or refused as they were queued.
public sealed record TakeOffSentMessages(string TopicId, IReadOnlyList<string> CorrelationIds) : ConversationArrival(TopicId);

public sealed record RemoveTrailingErrors(string TopicId) : ConversationArrival(TopicId);

// The message a retry sends again, taken back so the retry stands in its place.
public sealed record RemoveLastMessage(string TopicId) : ConversationArrival(TopicId);

// The page has no more business with the conversation: deleted, or no longer this person's to see.
public sealed record ClearMessages(string TopicId) : ConversationArrival(TopicId);
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using WebChat.Client.Extensions;
using WebChat.Client.Models;

namespace WebChat.Client.State.Messages;

// What can reach the page of one conversation, from the hub, from this device or from the person. Each says
// what arrived and never how it goes in: which message it is, where it goes and whether it replaces what the
// page shows or goes on from it are PageConversation's to decide.
public abstract record ConversationArrival(string TopicId) : IAction;

// The conversation as the hub keeps it, read whole.
public sealed record MessagesLoaded(string TopicId, IReadOnlyList<ChatMessageModel> Messages) : ConversationArrival(TopicId)
{
    public static MessagesLoaded Of(string topicId, IEnumerable<ChatHistoryMessage> history) =>
        new(topicId, [.. history.Select(kept => kept.ToChatMessageModel())]);
}

// A conversation opened before the hub could be asked for it, drawn as this device last kept it.
public sealed record ConversationRestored(string TopicId, IReadOnlyList<ChatMessageModel> Messages) : ConversationArrival(TopicId);

// A reply in flight, as the hub says its stream stands: everything the stream carried so far, the message being
// written last. History: the conversation as read beside it, where the page had to read it. WasAway: the page
// heard nothing for a while, so what it shows is as old as that.
public sealed record ReplyResumed(
    string TopicId, StreamState State, IReadOnlyList<ChatHistoryMessage>? History = null, bool WasAway = false)
    : ConversationArrival(TopicId);

// More of one message of a reply, by the id its provider groups it by. FromItsStart: the wire says the message
// from its first word, rather than going on from what was drawn of it.
public sealed record ReplyWritten(string TopicId, ChatMessageModel Piece, bool FromItsStart = false) : ConversationArrival(TopicId);

// A reply read whole off its own send's wire while another held the topic, for whatever of it the holder never
// drew.
public sealed record ReplyMissed(string TopicId, IReadOnlyList<ChatMessageModel> Messages) : ConversationArrival(TopicId);

// A message the person sends from this page, on its way to the hub: named here, since the stream and
// whatever refuses it speak of it by that name.
public sealed record MessageSent(string TopicId, ChatMessageModel Message) : ConversationArrival(TopicId)
{
    public static MessageSent Of(
        string topicId, string content, string? senderId, IReadOnlyList<AttachmentReference>? attachments) =>
        new(topicId, new ChatMessageModel
        {
            Role = "user",
            Content = content,
            CorrelationId = Guid.NewGuid().ToString("N"),
            SenderId = senderId,
            Timestamp = DateTimeOffset.UtcNow,
            Attachments = attachments is { Count: > 0 } ? attachments : null
        });

    public string SentAs => Message.CorrelationId!;
}

// A message the person sends from this page behind a reply still running: it waits in the hub's queue and is
// drawn by nobody now. The hub writes it on the stream as its turn starts, under this name.
public sealed record MessageQueued(string TopicId, string SentAs) : ConversationArrival(TopicId)
{
    public static MessageQueued Of(string topicId) => new(topicId, Guid.NewGuid().ToString("N"));
}

// A person's message off the topic's stream. The page that sent it shows it already; anybody else's —
// another person's in a shared topic, this person's on another device — reaches the page here and nowhere else.
public sealed record PersonsMessageStreamed(string TopicId, ChatMessageModel Message) : ConversationArrival(TopicId);

// What went wrong with a reply, or with the send that asked for one. SentAs: the send whose own wire said so,
// where another member's turn may have been drawn after that send's message meanwhile.
public sealed record ReplyFailed(string TopicId, string Error, DateTimeOffset At, string? SentAs = null)
    : ConversationArrival(TopicId);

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
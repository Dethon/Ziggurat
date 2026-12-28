using Domain.DTOs.Channel;

namespace Domain.DTOs.WebChat;

// A person's turn as a page sends it. SentAs is the page's own id for it, by which the stream, a refusal and a
// page asking again after a lost answer speak of it. RerunOf: the message the conversation ends on, answered
// again (a reroll). Continuation: the cut-off last reply carried on, with no words of the person's. RetryOf: the
// failed message these words say again, whose place they take (ChannelMessageNotification.RetryOf).
public sealed record TurnRequest(
    string TopicId,
    string SentAs,
    string Message = "",
    AgentConfigPatch? ConfigPatch = null,
    IReadOnlyList<AttachmentReference>? Attachments = null,
    string? RerunOf = null,
    bool Continuation = false,
    bool Spoken = false,
    string? RetryOf = null);

public enum SendOutcome
{
    // The agent has it, and its reply comes on Stream.
    Started,

    // It waits behind the reply running on Stream, or went back to its sender as a stop's returned messages do.
    Queued,

    // Never taken, for the reason in Refusal: its words are the sender's to have back.
    Refused
}

// Stream numbers the topic's streams, the later the greater: a page told one started knows by it whether it is
// the one it already follows.
public sealed record SendReceipt(SendOutcome Outcome, string? Refusal = null, long? Stream = null)
{
    public static SendReceipt Refused(string refusal) => new(SendOutcome.Refused, refusal);
}
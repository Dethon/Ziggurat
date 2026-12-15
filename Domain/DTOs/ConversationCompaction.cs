namespace Domain.DTOs;

// A conversation's summary, standing for everything in it up to where it ends (CompactedConversation).
// Two ends, one of them set:
//   AfterCallId    the round of tools that ended with this call's result: a summary written while a
//                  turn was at work, whose own messages are not kept yet and have no names.
//   ThroughTurnId  the turn begun by the message kept under this name, its answer included: a summary
//                  the person asked for (/compact), which ends with that ask and what the host said to it.
// A call's id or a message's name rather than a count or a place: a conversation is edited, forked and
// rerolled, and the stored one is not message for message what the turn that wrote the summary held.
public sealed record ConversationCompaction(string Summary, string? AfterCallId = null, string? ThroughTurnId = null)
{
    public static ConversationCompaction AfterCall(string callId, string summary) => new(summary, AfterCallId: callId);

    public static ConversationCompaction OfTurn(string entryId, string summary) => new(summary, ThroughTurnId: entryId);
}
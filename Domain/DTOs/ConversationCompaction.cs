namespace Domain.DTOs;

// A conversation's summary, standing for everything in it up to the round of tools that ended with
// the result of this call (CompactedConversation). The call rather than a count or a place: a
// conversation is edited, forked and rerolled, and the stored one is not message for message what the
// turn that wrote the summary held, while a result keeps its call's id wherever it is read.
public sealed record ConversationCompaction(string AfterCallId, string Summary);
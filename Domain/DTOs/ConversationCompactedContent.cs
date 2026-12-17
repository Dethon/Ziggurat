using Domain.DTOs.WebChat;

namespace Domain.DTOs;

// The conversation being summarised while its turn is at work, said beside the reply that waits on the
// summary: as it is begun, once it is written, and taken back where it did not come (CompactionMark). On
// the last call of the round the summary ends with, which is where a page draws it.
public sealed class ConversationCompactedContent(string callId, CompactionMark mark) : BesideReplyContent(callId)
{
    public CompactionMark Mark { get; } = mark;
}
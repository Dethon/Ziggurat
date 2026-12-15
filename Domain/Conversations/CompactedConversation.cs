using Domain.DTOs;
using Domain.Prompts;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// A conversation as a model reads it once it has been summarised: the summary, the message the
// person's turn began with if the summary covers it, and everything after the round the summary
// ended on. A view of the copy that goes to the wire: the stored conversation is whole, and a reader
// is shown all of it.
//
// The summary is a user-role note, for the reason every host note is (SpokenTurnNote), and stands
// ahead of the person's message, so that message is still where the turn begins for whatever asks.
public static class CompactedConversation
{
    // Where a summary written now would end: the call whose result closes the last round, or null
    // where the conversation ends on anything else, which no later read could find again.
    public static string? EndOf(IReadOnlyList<ChatMessage> messages) =>
        messages.LastOrDefault() is { } last && last.Role == ChatRole.Tool
            ? last.Contents.OfType<FunctionResultContent>().LastOrDefault()?.CallId
            : null;

    // The conversation itself where it has no summary, or no longer holds the round its summary
    // ended on: edited away, forked or rerolled, what the summary describes is another line.
    public static IReadOnlyList<ChatMessage> AsRead(IReadOnlyList<ChatMessage> messages, ConversationCompaction? compaction)
    {
        var end = compaction is null
            ? -1
            : messages.ToList().FindLastIndex(m =>
                m.Role == ChatRole.Tool && m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == compaction.AfterCallId));
        if (end < 0)
        {
            return messages;
        }

        var turn = messages.ToList().FindLastIndex(Transcript.StartsPersonsTurn);
        return
        [
            .. messages.Take(end + 1).Where(m => m.Role == ChatRole.System),
            new ChatMessage(ChatRole.User, CompactionPrompt.Summarised(compaction!.Summary)),
            .. turn >= 0 && turn <= end ? [messages[turn]] : Array.Empty<ChatMessage>(),
            .. messages.Skip(end + 1)
        ];
    }
}
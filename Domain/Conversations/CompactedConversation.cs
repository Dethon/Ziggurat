using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Extensions;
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

    // The call a reader finds that round by: the last the model made in it, which is the last drawn
    // (TurnLayout), where the result the round closed on may be any of its calls'. The call itself
    // where the line does not hold the message that made it.
    public static string LastCallOfRound(IReadOnlyList<ChatMessage> messages, string callId) =>
        messages.LastOrDefault(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == callId))
            ?.Contents.OfType<FunctionCallContent>().Last().CallId ?? callId;

    // What a new summary keeps of where the ones before it were written: the places the conversation
    // still holds. One edited or rerolled away is dropped with its call.
    public static IReadOnlyDictionary<string, CompactionMark>? MarksKept(
        IReadOnlyList<ChatMessage> messages, ConversationCompaction? compaction)
    {
        var calls = messages.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.CallId).ToHashSet();
        return compaction?.Marks?.Where(mark => calls.Contains(mark.Key)).ToDictionary() is { Count: > 0 } kept ? kept : null;
    }

    // The conversation itself where it has no summary, or no longer holds what its summary ended on:
    // edited away, forked or rerolled, what the summary describes is another line.
    public static IReadOnlyList<ChatMessage> AsRead(IReadOnlyList<ChatMessage> messages, ConversationCompaction? compaction)
    {
        var end = EndIn(messages, compaction);
        if (end < 0)
        {
            return messages;
        }

        // A summary written while a turn was at work keeps that turn's message in view, and goes on
        // keeping it once the turn is over: the turn's last request read the summary, that message and
        // what came after, and the next message's request must begin the same way or the provider is
        // sent all of it again as new, which is the long turn's whole tail. One that ends with a turn
        // stands for that turn too.
        var covered = messages.Take(end + 1).ToList();
        var turn = compaction!.AfterCallId is null ? -1 : covered.FindLastIndex(Transcript.StartsPersonsTurn);
        return
        [
            .. covered.Where(m => m.Role == ChatRole.System),
            new ChatMessage(ChatRole.User, CompactionPrompt.Summarised(compaction.Summary)),
            .. turn >= 0 ? [covered[turn]] : Array.Empty<ChatMessage>(),
            .. messages.Skip(end + 1)
        ];
    }

    // How many messages a summary written now would stand for that the one kept does not: none where
    // nothing has been said since it, or at all.
    public static int NotYetSummarised(IReadOnlyList<ChatMessage> messages, ConversationCompaction? compaction) =>
        messages.Skip(EndIn(messages, compaction) + 1).Count(m => m.Role != ChatRole.System);

    // The last message the summary stands for, or -1 where the conversation does not hold its end.
    private static int EndIn(IReadOnlyList<ChatMessage> messages, ConversationCompaction? compaction)
    {
        var line = messages.ToList();
        return compaction switch
        {
            { AfterCallId: { } call } => line.FindLastIndex(m =>
                m.Role == ChatRole.Tool && m.Contents.OfType<FunctionResultContent>().Any(r => r.CallId == call)),
            { ThroughTurnId: { } name } when line.FindLastIndex(m => m.Role == ChatRole.User && m.GetEntryId() == name) is >= 0 and var asked =>
                asked + line.Skip(asked + 1).TakeWhile(m => !Transcript.StartsPersonsTurn(m)).Count(),
            _ => -1
        };
    }
}
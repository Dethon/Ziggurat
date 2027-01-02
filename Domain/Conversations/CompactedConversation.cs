using Domain.Agents;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Domain.Memory;
using Domain.Prompts;
using Domain.Skills;
using Domain.Tools.Todo;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// A conversation as a model reads it once it has been summarised: the skills loaded in what it covers and the
// person's own latest messages there, word for word, the summary, the to-do list as it stood there, the message the
// person's turn began with if the summary covers it, and everything after the round the summary ended on. A view of the
// copy that goes to the wire: the stored conversation is whole, and a reader is shown all of it.
//
// The summary is a user-role note, for the reason every host note is (SpokenTurnNote), and stands
// ahead of the person's message, so that message is still where the turn begins for whatever asks.
public static class CompactedConversation
{
    // How much of what the person said a summary is read after, newest first: Codex's own measure
    // (2026-12-18), under a tenth of the smallest size a deployment's model is summarised at.
    public const int PersonsWordsTokens = 20_000;

    // Where a summary written now would end: the call whose result closes the last round, or null
    // where the conversation ends on anything else, which no later read could find again.
    public static string? EndOf(IReadOnlyList<ChatMessage> messages) =>
        messages.LastOrDefault() is { } last && last.Role == ChatRole.Tool
            ? last.Contents.OfType<FunctionResultContent>().LastOrDefault()?.CallId
            : null;

    // Where a summary written before a turn's first request would end: with the turn before, by the
    // name its message was kept under, and where this turn begins, at the first of the person's
    // messages the conversation ends on (steers waiting at a turn's end, a message stopped before its
    // answer). Null where it ends on anything else, no turn came before, or that turn's message has no
    // name yet.
    public static (string ThroughTurnId, int TurnFrom)? BeforeTurn(IReadOnlyList<ChatMessage> messages)
    {
        var from = messages.Count - messages.Reverse().TakeWhile(Transcript.StartsPersonsTurn).Count();
        return from < messages.Count && messages.Take(from).LastOrDefault(Transcript.StartsPersonsTurn)?.GetEntryId() is { } name
            ? (name, from)
            : null;
    }

    // The call a reader finds that round by: the last the model made in it, which is the last drawn
    // (TurnLayout), where the result the round closed on may be any of its calls'. The call itself
    // where the line does not hold the message that made it.
    public static string LastCallOfRound(IReadOnlyList<ChatMessage> messages, string callId) =>
        messages.LastOrDefault(m => m.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == callId))
            ?.Contents.OfType<FunctionCallContent>().Last().CallId ?? callId;

    // The last call the model made in the conversation: its latest round's, as that round is found by.
    public static string? LastCallIn(IReadOnlyList<ChatMessage> messages) =>
        messages.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).LastOrDefault()?.CallId;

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
    // canLookBack: whether the turn's tools reach the conversation as it was (ConversationFileSystem), which the summary then
    // says.
    public static IReadOnlyList<ChatMessage> AsRead(
        IReadOnlyList<ChatMessage> messages, ConversationCompaction? compaction, bool canLookBack = false)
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
        var words = PersonsWords(covered.Where((_, at) => at != turn));
        var told = words.Count > 0
            ? CompactionPrompt.SummarisedAfterWords(compaction.Summary)
            : CompactionPrompt.Summarised(compaction.Summary);
        var summary = new ChatMessage(ChatRole.User, canLookBack ? $"{told}\n\n{CompactionPrompt.KeptInFull}" : told);
        summary.MarkSummary();
        return
        [
            .. covered.Where(m => m.Role == ChatRole.System),
            .. SkillsLoaded(covered),
            .. words,
            summary,
            .. TodosLeft(covered),
            .. turn >= 0 ? [covered[turn]] : Array.Empty<ChatMessage>(),
            .. messages.Skip(end + 1)
        ];
    }

    // Whoever asks whether a skill is loaded asks the stored conversation (SkillLoadTool.LoadedIn), and the model is told a
    // loaded one stays: so its text stays, never cut, as the summary is not. First, where it reads the same from one summary
    // to the next for as long as no other skill is loaded.
    private static IEnumerable<ChatMessage> SkillsLoaded(IReadOnlyList<ChatMessage> covered)
    {
        if (SkillLoadTool.TextsIn(covered) is not { Count: > 0 } texts)
        {
            return [];
        }

        var skills = new ChatMessage(ChatRole.User, CompactionPrompt.SkillsKept(texts));
        skills.MarkSummary();
        return [skills];
    }

    // The to-do list as the covered part left it. Of the covered messages only, so that it reads the same until the next
    // summary: one written since stands where it was written.
    private static IEnumerable<ChatMessage> TodosLeft(IReadOnlyList<ChatMessage> covered)
    {
        if (TodoList.LatestIn(covered) is not { Items.Count: > 0 } list)
        {
            return [];
        }

        var todos = new ChatMessage(ChatRole.User, CompactionPrompt.TodosKept(list));
        todos.MarkSummary();
        return [todos];
    }

    // The summary a rewritten conversation keeps. One that covers what the rewrite changed stands for nothing from
    // then on, and the next turn reads the conversation whole, once: a corrected message keeps its turn's calls, so
    // the summary would still be found by the call it ends on and go on saying what was corrected. Where the
    // conversation was summarised is still drawn.
    public static ConversationCompaction AfterRewrite(
        IReadOnlyList<ChatMessage> before, IReadOnlyList<ChatMessage> after, ConversationCompaction compaction)
    {
        IEnumerable<string?> covered(IReadOnlyList<ChatMessage> line) =>
            line.Take(EndIn(line, compaction) + 1).Select(m => m.GetEntryId());
        return covered(before).SequenceEqual(covered(after))
            ? compaction
            : compaction with { AfterCallId = null, ThroughTurnId = null };
    }

    // How many messages a summary written now would stand for that the one kept does not: none where
    // nothing has been said since it, or at all.
    public static int NotYetSummarised(IReadOnlyList<ChatMessage> messages, ConversationCompaction? compaction) =>
        messages.Skip(EndIn(messages, compaction) + 1).Count(m => m.Role != ChatRole.System);

    // What the person said in the messages a summary covers, the latest that fit their budget, each a
    // copy of its words alone: the host's, so nothing reads it for a turn's model or effort. Theirs
    // alone, which neither Continue's hidden ask nor /compact is. Chosen of the covered messages only,
    // so every request until the next summary begins with the same ones.
    //
    // A loop: each message's room is what the newer ones left, and the first that finds none ends it.
    private static IReadOnlyList<ChatMessage> PersonsWords(IEnumerable<ChatMessage> covered)
    {
        var newestFirst = covered
            .Where(m => Transcript.StartsPersonsTurn(m) && !m.IsCompaction())
            .Select(Said)
            .Where(said => said.Length > 0)
            .Reverse();
        var kept = new List<ChatMessage>();
        var left = PersonsWordsTokens;
        foreach (var said in newestFirst)
        {
            if (left <= 0)
            {
                break;
            }

            var whole = PromptTokens.Estimate(said);
            kept.Insert(0, new ChatMessage(ChatRole.User, whole <= left ? said : CutToFit(said, left)));
            left -= whole;
        }

        return kept;
    }

    // What a message says as it was sent, who said it and when included, but not the recall block or the
    // side chat's note it was decorated with: the memory and the main chat of its moment, read again with
    // every later message.
    private static string Said(ChatMessage message)
    {
        string?[] decorations =
        [
            message.GetMemoryContext() is { } memory ? RecallBlock.Render(memory) : null,
            message.GetSideChat() is { } note ? TurnDecoration.SideChatBlock(note) : null,
            message.IsMainChatsNews() ? SideChatPrompt.News : null
        ];
        return string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text).Where(text => !decorations.Contains(text)));
    }

    // Its start, which says what it was, and its end, which is usually what was asked.
    private static string CutToFit(string said, int tokens)
    {
        var half = tokens * 4 / 2;
        return $"{said[..half]}\n\n{CompactionPrompt.Cut}\n\n{said[^half..]}";
    }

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
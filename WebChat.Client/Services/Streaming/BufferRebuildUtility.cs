using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.Services.Streaming;

public record BufferResumeResult(
    List<ChatMessageModel> MergedMessages,
    ChatMessageModel StreamingMessage);

public static class BufferRebuildUtility
{
    public static BufferResumeResult ResumeFromBuffer(
        IReadOnlyList<ChatStreamMessage> buffer,
        IReadOnlyList<ChatMessageModel> existingHistory,
        string? currentPrompt,
        string? currentSenderId)
    {
        var historyById = existingHistory
            .Where(m => !string.IsNullOrEmpty(m.MessageId))
            .ToDictionary(m => m.MessageId!, m => m);

        var (completedTurns, rawStreamingMessage) = RebuildFromBuffer(buffer);

        var historyContent = existingHistory
            .Where(m => m.Role == "assistant" && !string.IsNullOrEmpty(m.Content))
            .Select(m => m.Content)
            .ToHashSet();
        var known = KnownSteps.Of(existingHistory);

        // What the stream carried is placed in the stream's order against what the page shows already: a
        // message the page shows (an assistant's by its id, a person's as Shown tells) is an anchor,
        // and everything new follows the last anchor before it. A person's message is placed like any
        // other: a steer cuts a reply mid-stream, and drawn anywhere but where the stream wrote it, the
        // reply it cut and the answer to it read as one. An anchor only moves down the page: words that
        // match an older message above it ("ok", again) are a new message, not that one.
        //
        // A turn the history holds is drawn from the history alone, which holds everything it did: the
        // stream's copy of it is messages the history draws as steps of others (a call with no words,
        // blank lines before one, a thought it keeps the start of), and each drawn again as a message
        // of its own cut the reply into separate bubbles.
        var held = HeldTurns([.. completedTurns, rawStreamingMessage], historyById);
        var streamingMessage = known.Without(StripKnownContent(rawStreamingMessage, historyContent));
        if (held.Contains(completedTurns.Count))
        {
            // An outlined history does not say what was thought, so it is not known by its words.
            streamingMessage = streamingMessage with { Reasoning = null };
        }

        var placeOf = existingHistory
            .Select((message, index) => (message, index))
            .ToDictionary(m => m.message, m => m.index, (IEqualityComparer<ChatMessageModel>)ReferenceEqualityComparer.Instance);
        var firstAnchor = -1;
        var anchor = -1;
        var followingNew = new Dictionary<int, List<ChatMessageModel>>();
        var leadingNew = new List<ChatMessageModel>();
        var carriedAPersonsMessage = false;

        foreach (var (turn, at) in completedTurns.Select((turn, at) => (turn, at)))
        {
            ChatMessageModel? shown;
            ChatMessageModel? fresh;
            if (turn.Role == "user")
            {
                carriedAPersonsMessage = true;
                shown = Shown(existingHistory.Skip(anchor + 1), turn.SenderId, turn.Content, turn.CorrelationId)
                        ?? (turn.CorrelationId is null ? null : existingHistory.LastOrDefault(m => m.CorrelationId == turn.CorrelationId));
                fresh = shown is null ? turn : null;
            }
            else if (!turn.HasContent)
            {
                continue;
            }
            else
            {
                shown = string.IsNullOrEmpty(turn.MessageId) ? null : historyById.GetValueOrDefault(turn.MessageId);

                // What the history already holds a step of (a kept turn's calls, under the reply they led
                // to) is not new: drawn again, its calls would show twice.
                fresh = shown is null && !held.Contains(at) && known.Without(turn) is { HasContent: true } unknown ? unknown : null;
            }

            if (shown is not null && placeOf[shown] > anchor)
            {
                anchor = placeOf[shown];
                firstAnchor = firstAnchor < 0 ? anchor : firstAnchor;
            }

            if (fresh is null)
            {
                continue;
            }

            if (anchor < 0)
            {
                leadingNew.Add(fresh);
            }
            else if (followingNew.TryGetValue(anchor, out var following))
            {
                following.Add(fresh);
            }
            else
            {
                followingNew[anchor] = [fresh];
            }
        }

        // The page as it is, an anchor drawn as the page has it (the history holds everything its turn
        // did), with what is new after it. What came before every anchor goes before the first of them,
        // or last when the page shows nothing the stream carried.
        var merged = existingHistory
            .SelectMany((message, index) => (IEnumerable<ChatMessageModel>)
            [
                .. index == firstAnchor ? leadingNew : [],
                message,
                .. followingNew.GetValueOrDefault(index, [])
            ])
            .ToList();

        // A buffer that kept no user message (past its ceiling it lets go of the oldest) still names its prompt.
        if (!carriedAPersonsMessage && !string.IsNullOrEmpty(currentPrompt) && !IsShown(existingHistory, currentSenderId, currentPrompt))
        {
            merged.Add(new ChatMessageModel { Role = "user", Content = currentPrompt, SenderId = currentSenderId });
        }

        if (firstAnchor < 0)
        {
            merged.AddRange(leadingNew);
        }

        return new BufferResumeResult(merged, streamingMessage);
    }

    // The stream's messages, by their place in it, of every turn the history holds: a turn runs from a
    // person's message to the next, and the history holds it once it names one of its messages (an entry
    // id), which a message the page drew off the stream does not have until its turn is kept.
    private static HashSet<int> HeldTurns(
        IReadOnlyList<ChatMessageModel> stream, IReadOnlyDictionary<string, ChatMessageModel> pageById)
    {
        var turn = 0;
        return stream
            .Select((message, at) => (message, at, Turn: message.Role == "user" ? ++turn : turn))
            .GroupBy(m => m.Turn)
            .Where(messages => messages.Any(m =>
                m.message.MessageId is { } id && pageById.GetValueOrDefault(id) is { EntryId: not null }))
            .SelectMany(messages => messages.Select(m => m.at))
            .ToHashSet();
    }

    // How far back a page is looked through for a message a stream carried: a stream carries only
    // the turns sent while it ran, and the persisted history ends with them.
    private const int ShownWindow = 4;

    // Whether the page already shows this person's message: the stream's copy of a message the page
    // drew when it was sent, or loaded with the history, is not a new one. A message drawn from a send
    // carries that send's id, so it is the one shown exactly when the ids match — the same words sent
    // again ("ok", twice) are a message of their own. One loaded with the history carries none, and
    // is matched by who sent it and its words among the page's last few.
    public static bool IsShown(
        IReadOnlyList<ChatMessageModel> page, string? senderId, string content, string? correlationId = null) =>
        Shown(page, senderId, content, correlationId) is not null;

    private static ChatMessageModel? Shown(
        IEnumerable<ChatMessageModel> page, string? senderId, string content, string? correlationId)
    {
        var shown = page.ToList();
        return (correlationId is null ? null : shown.LastOrDefault(m => m.CorrelationId == correlationId))
               ?? shown.Where(m => m.Role == "user")
                   .TakeLast(ShownWindow)
                   .LastOrDefault(m => (m.CorrelationId is null || correlationId is null) && m.Content == content
                                       && (m.SenderId == senderId || m.SenderId is null || senderId is null));
    }

    internal static (List<ChatMessageModel> CompletedTurns, ChatMessageModel StreamingMessage) RebuildFromBuffer(
        IReadOnlyList<ChatStreamMessage> bufferedMessages)
    {
        var completedTurns = new List<ChatMessageModel>();
        var currentAssistantMessage = new ChatMessageModel { Role = "assistant" };

        if (bufferedMessages.Count == 0)
        {
            return (completedTurns, currentAssistantMessage);
        }

        var ordered = bufferedMessages.OrderBy(m => m.SequenceNumber).ToList();
        string? currentMessageId = null;
        for (var i = 0; i < ordered.Count; i++)
        {
            var msg = ordered[i];

            if (msg.UserMessage is not null)
            {
                currentAssistantMessage = FinalizeAssistantTurn(completedTurns, currentAssistantMessage);

                completedTurns.Add(new ChatMessageModel
                {
                    Role = "user",
                    Content = msg.Content ?? "",
                    CorrelationId = msg.UserMessage.CorrelationId,
                    SenderId = msg.UserMessage.SenderId,
                    SenderName = msg.UserMessage.SenderName,
                    Timestamp = msg.UserMessage.Timestamp,
                    Attachments = msg.Attachments
                });
                continue;
            }

            if (currentMessageId is not null && msg.MessageId != currentMessageId)
            {
                currentAssistantMessage = FinalizeAssistantTurn(completedTurns, currentAssistantMessage);
            }

            currentMessageId = msg.MessageId;

            if (!string.IsNullOrEmpty(msg.Content) ||
                !string.IsNullOrEmpty(msg.Reasoning) ||
                msg.Tools is { Count: > 0 })
            {
                currentAssistantMessage = AccumulateChunk(currentAssistantMessage, msg);
            }

            if (!msg.IsComplete)
            {
                continue;
            }

            // Only finalize on IsComplete when the next assistant chunk has a different
            // MessageId (or there is none). This matches streaming, which accumulates all
            // chunks for the same MessageId into a single message regardless of IsComplete.
            var nextMessageId = NextAssistantMessageId(ordered, i);
            if (nextMessageId is null || nextMessageId != currentMessageId)
            {
                currentAssistantMessage = FinalizeAssistantTurn(completedTurns, currentAssistantMessage);
            }
        }

        return (completedTurns, currentAssistantMessage);
    }

    private static string? NextAssistantMessageId(List<ChatStreamMessage> ordered, int currentIndex)
    {
        for (var j = currentIndex + 1; j < ordered.Count; j++)
        {
            if (ordered[j].UserMessage is null)
            {
                return ordered[j].MessageId;
            }
        }

        return null;
    }

    private static ChatMessageModel FinalizeAssistantTurn(
        List<ChatMessageModel> completedTurns,
        ChatMessageModel currentMessage)
    {
        if (currentMessage.HasContent)
        {
            completedTurns.Add(currentMessage);
        }

        return new ChatMessageModel { Role = "assistant" };
    }

    private static ChatMessageModel StripKnownContent(ChatMessageModel message, HashSet<string> historyContent)
    {
        if (string.IsNullOrEmpty(message.Content))
        {
            return message;
        }

        if (historyContent.Any(known => known.Contains(message.Content)))
        {
            return message with { Content = "" };
        }

        var content = message.Content;
        foreach (var known in historyContent.Where(known => content.StartsWith(known)))
        {
            content = content[known.Length..].TrimStart();
        }

        return content != message.Content ? message with { Content = content } : message;
    }

    internal static ChatMessageModel AccumulateChunk(
        ChatMessageModel streamingMessage,
        ChatStreamMessage chunk)
    {
        if (!string.IsNullOrEmpty(chunk.MessageId) && streamingMessage.MessageId != chunk.MessageId)
        {
            streamingMessage = streamingMessage with { MessageId = chunk.MessageId };
        }

        if (!string.IsNullOrEmpty(chunk.Content) && !streamingMessage.IsKept)
        {
            streamingMessage = streamingMessage with
            {
                Content = string.IsNullOrEmpty(streamingMessage.Content)
                    ? chunk.Content
                    : streamingMessage.Content + chunk.Content
            };
        }

        if (!string.IsNullOrEmpty(chunk.Reasoning) && !streamingMessage.IsKept)
        {
            streamingMessage = streamingMessage with
            {
                Reasoning = string.IsNullOrEmpty(streamingMessage.Reasoning)
                    ? chunk.Reasoning
                    : streamingMessage.Reasoning + chunk.Reasoning
            };
        }

        // A call's answer comes under the call's own id and folds into it.
        if (chunk.Tools is { Count: > 0 } tools)
        {
            streamingMessage = streamingMessage with { Tools = ToolCallStep.Upsert(streamingMessage.Tools, tools) };
        }

        if (chunk.Timestamp is not null)
        {
            streamingMessage = streamingMessage with { Timestamp = chunk.Timestamp };
        }

        return streamingMessage;
    }

    // The calls and reasoning the page's messages already show, from the history (a reply's steps) or a
    // stream (a message's own): a resumed buffer's copy of one is no new step. A call is known as far as it
    // got (ToolCallStep.Progress): its answer is new to a page that drew it unanswered, which is what a
    // dropped wire leaves, and so is what its worker did since. One a history outlines is known whole.
    private sealed record KnownSteps(IReadOnlyDictionary<string, int> Calls, IReadOnlySet<string> Reasoning)
    {
        public static KnownSteps Of(IReadOnlyList<ChatMessageModel> messages)
        {
            var steps = messages
                .SelectMany(m => (m.Steps ?? []).Concat(m.StepsAfter ?? [])
                    .Select(s => (Step: s, Outlined: m.StepsOutlined))
                    .Concat((m.Tools ?? []).Select(t => (Step: new TurnStep(Tool: t), Outlined: false)))
                    .Append((Step: new TurnStep(Reasoning: m.Reasoning), Outlined: false)))
                .ToList();
            return new KnownSteps(
                steps.Where(s => s.Step.Tool is not null)
                    .GroupBy(s => s.Step.Tool!.CallId)
                    .ToDictionary(g => g.Key, g => g.Max(s => s.Outlined ? int.MaxValue : s.Step.Tool!.Progress)),
                steps.Select(s => s.Step.Reasoning).OfType<string>().ToHashSet());
        }

        public ChatMessageModel Without(ChatMessageModel message) => message with
        {
            Tools = message.Tools?.Where(IsNew).ToList() is { Count: > 0 } tools ? tools : null,
            Reasoning = message.Reasoning is { } reasoning && Reasoning.Contains(reasoning) ? null : message.Reasoning
        };

        private bool IsNew(ToolCallStep tool) =>
            !Calls.TryGetValue(tool.CallId, out var had) || tool.Progress > had;
    }
}
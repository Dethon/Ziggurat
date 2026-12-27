using Domain.DTOs.WebChat;
using WebChat.Client.Extensions;
using WebChat.Client.Models;

namespace WebChat.Client.State.Messages;

// A reply in flight taken up from what its stream has written, over what the page shows or the history just read.
public sealed partial record PageConversation
{
    // The message a resumed reply is still writing, where the page has none for it: the live buffer's to draw,
    // and empty when the page's own message is all there is of it.
    public ChatMessageModel LeftToTheLiveBuffer(ReplyResumed resumed) => TakenUp(resumed).Live;

    // What the stream carried is placed in the stream's order against what the page shows already: a message
    // the page shows is an anchor, and everything new follows the last anchor before it. A person's message is
    // placed like any other: a steer cuts a reply mid-stream, and drawn anywhere but where the stream wrote it,
    // the reply it cut and the answer to it read as one. An anchor only moves down the page: words that match
    // an older message above it ("ok", again) are a new message, not that one.
    //
    // A turn the history holds is drawn from the history alone, which holds everything it did: the stream's
    // copy of it is messages the history draws as steps of others (a call with no words, blank lines before
    // one, a thought it keeps the start of), and each drawn again as a message of its own cut the reply into
    // separate bubbles.
    private (IReadOnlyList<ChatMessageModel> Messages, ChatMessageModel Live) TakenUp(ReplyResumed a)
    {
        // The read is what the page goes on from only while it has nothing newer: a send made during it reads the
        // conversation too, and draws on that a message this read knows nothing of.
        IReadOnlyList<ChatMessageModel> page = a.History is { } read && (a.WasAway || !IsLoaded)
            ? [.. read.Select(kept => kept.ToChatMessageModel())]
            : Messages;
        var (written, writing) = Streamed(a.State.BufferedMessages);
        var held = HeldTurns([.. written, writing], page);
        var known = KnownSteps.Of(page);

        // The page can hold the half of a message its last reader drew before it broke off, and the stream has
        // all of it: the bubble goes on to where the stream has got.
        var grown = written.Append(writing)
            .Select((message, at) => (Message: message, ShownAt: held.Contains(at) ? -1 : PlaceOf(page, message.MessageId)))
            .Where(m => m.ShownAt >= 0 && !page[m.ShownAt].IsKept)
            .GroupBy(m => m.ShownAt)
            .ToDictionary(m => m.Key, m => m.Aggregate(page[m.Key], (shown, copy) => AsFarAs(shown, known.Without(copy.Message))));

        var anchor = -1;
        var firstAnchor = -1;
        var newAfter = new Dictionary<int, List<ChatMessageModel>> { [-1] = [] };
        foreach (var (message, at) in written.Select((message, at) => (message, at)))
        {
            var isPersons = message.Role == "user";
            var shownAt = isPersons ? PlaceOfPersons(page, message, anchor, held.Contains(at)) : PlaceOf(page, message.MessageId);
            if (shownAt > anchor)
            {
                anchor = shownAt;
                firstAnchor = firstAnchor < 0 ? anchor : firstAnchor;
                newAfter[anchor] = [];
            }

            // What the history already holds a step of (a kept turn's calls, under the reply they led to) is
            // not new: drawn again, its calls would show twice.
            var unknown = isPersons ? message : known.Without(message);
            if (shownAt < 0 && (isPersons || (!held.Contains(at) && unknown.HasContent)))
            {
                newAfter[anchor].Add(unknown);
            }
        }

        // A buffer that kept no person's message (past its ceiling it lets go of the oldest) still names its
        // prompt.
        var prompt = new ChatMessageModel
        {
            Role = "user", Content = a.State.CurrentPrompt ?? "", SenderId = a.State.CurrentSenderId,
            CorrelationId = a.State.CurrentPromptSentAs
        };
        var unshownPrompt = prompt.HasContent && written.All(m => m.Role != "user") && PlaceOfPersons(page, prompt, isKept: held.Count > 0) < 0;

        // The page as it is, with what is new after each anchor. What came before every anchor goes before the
        // first of them, or last when the page shows nothing the stream carried.
        IReadOnlyList<ChatMessageModel> drawn =
        [
            .. page.SelectMany((message, at) => (IEnumerable<ChatMessageModel>)
            [
                .. at == firstAnchor ? newAfter[-1] : [],
                grown.GetValueOrDefault(at, message),
                .. newAfter.GetValueOrDefault(at, [])
            ]),
            .. unshownPrompt ? [prompt] : Array.Empty<ChatMessageModel>(),
            .. firstAnchor < 0 ? newAfter[-1] : []
        ];

        if (PlaceOf(page, writing.MessageId) >= 0)
        {
            return (drawn, Unwritten);
        }

        // An id tells the page's messages from this one, so words are asked only where there is none to go by:
        // a message without one, and a held turn, whose messages the history keeps under others. A reply often
        // begins with words an earlier one says too. An outlined history does not say what was thought, so a
        // held turn's is not known by its words.
        var isHeld = held.Contains(written.Count);
        var left = known.Without(WithoutWordsOf(
            page.Where(m => isHeld || writing.MessageId is null || m.MessageId is null), writing));
        left = isHeld ? left with { Reasoning = null } : left;

        if (!left.HasContent)
        {
            return (drawn, Unwritten);
        }

        // Drawn over an old copy, the message being written stays a message of the page's: it was one since the
        // wire was lost or the copy was drawn, and moved to the live buffer it would leave the page until the
        // buffer is next sampled.
        return a.History is not null && (a.WasAway || IsTheDevicesCopy) && left.MessageId is not null
            ? ([.. drawn, left], Unwritten)
            : (drawn, left);
    }

    // A message the page shows, as far as the stream's whole copy of it goes. The same one when that is no
    // further.
    private static ChatMessageModel AsFarAs(ChatMessageModel shown, ChatMessageModel copy)
    {
        var further = shown with
        {
            Content = copy.Content.Length > shown.Content.Length ? copy.Content : shown.Content,
            Reasoning = (copy.Reasoning?.Length ?? 0) > (shown.Reasoning?.Length ?? 0) ? copy.Reasoning : shown.Reasoning,
            Tools = copy.Tools is { } calls ? ToolCallStep.Upsert(shown.Tools, calls) : shown.Tools
        };
        return further.SaysMoreThan(shown) ? further : shown;
    }

    private static ChatMessageModel Unwritten { get; } = new() { Role = "assistant" };

    // The stream's messages, by their place in it, of every turn the page's copy holds kept: a turn runs from a
    // person's message to the next, and the history holds it once it names one of its messages (an entry
    // id), which a message the page drew off the stream does not have until its turn is kept.
    private static HashSet<int> HeldTurns(IReadOnlyList<ChatMessageModel> stream, IReadOnlyList<ChatMessageModel> page)
    {
        var kept = page.Where(m => m.EntryId is not null).Select(m => m.MessageId).OfType<string>().ToHashSet();
        var turn = 0;
        return stream
            .Select((message, at) => (message, at, Turn: message.Role == "user" ? ++turn : turn))
            .GroupBy(m => m.Turn)
            .Where(messages => messages.Any(m => m.message.MessageId is { } id && kept.Contains(id)))
            .SelectMany(messages => messages.Select(m => m.at))
            .ToHashSet();
    }

    private static ChatMessageModel WithoutWordsOf(IEnumerable<ChatMessageModel> page, ChatMessageModel message)
    {
        var said = page
            .Where(m => m.Role == "assistant" && !string.IsNullOrEmpty(m.Content))
            .Select(m => m.Content)
            .ToHashSet();
        return string.IsNullOrEmpty(message.Content) ? message
            : said.Any(known => known.Contains(message.Content)) ? message with { Content = "" }
            : message with
            {
                Content = said.Aggregate(message.Content, (left, known) =>
                    left.StartsWith(known, StringComparison.Ordinal) ? left[known.Length..].TrimStart() : left)
            };
    }

    // A stream's chunks as the messages they are pieces of, in its order: those it is done with, and the one it
    // is writing.
    private static (IReadOnlyList<ChatMessageModel> Written, ChatMessageModel Writing) Streamed(
        IReadOnlyList<ChatStreamMessage> buffer)
    {
        var chunks = buffer.OrderBy(chunk => chunk.SequenceNumber).ToList();
        var written = new List<ChatMessageModel>();
        var writing = Unwritten;
        string? writingId = null;

        foreach (var (chunk, at) in chunks.Select((chunk, at) => (chunk, at)))
        {
            if (chunk.UserMessage is not null)
            {
                close();
                written.Add(chunk.ToChatMessageModel());
                continue;
            }

            if (writingId is not null && chunk.MessageId != writingId)
            {
                close();
            }

            writingId = chunk.MessageId;
            var piece = chunk.ToChatMessageModel();
            writing = piece.HasContent ? writing.Then(piece) : writing;

            // An end marker ends its message only when nothing more of the message follows, as the page reading
            // the stream live takes it.
            if (chunk.IsComplete
                && (chunks.Skip(at + 1).FirstOrDefault(next => next.UserMessage is null)?.MessageId is not { } next
                    || next != writingId))
            {
                close();
            }
        }

        return (written, writing);

        void close()
        {
            if (writing.HasContent)
            {
                written.Add(writing);
            }

            writing = Unwritten;
        }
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
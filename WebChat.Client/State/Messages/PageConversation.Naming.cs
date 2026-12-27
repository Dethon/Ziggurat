using Domain.DTOs.WebChat;
using WebChat.Client.Extensions;
using WebChat.Client.Models;

namespace WebChat.Client.State.Messages;

// What the page drew, read against the history that has kept it since.
public sealed partial record PageConversation
{
    // Nothing the page drew waits for the agent to keep it. A call drawn last with nothing said under it is a
    // reply whose words this page never got (it ended while the page was taking it up again): it still waits,
    // however much is named. So does one that failed after a call of it answered, which is kept as far as it got.
    public bool AllItDrewIsKept =>
        Messages.LastOrDefault() is not
        { Role: "assistant", EntryId: null, IsError: false, NoReply: false, Tools.Count: > 0, HasWords: false }
        && !FailedAfterACallNotKept
        && Messages.All(m => m.EntryId is not null || m.IsError || m.NoReply
                             || m is { HasWords: false, Attachments: not { Count: > 0 } });

    // Such a reply is stored under the name of its last call, unless it had said something: then it goes by its words,
    // and no call after them is ever named.
    private bool FailedAfterACallNotKept
    {
        get
        {
            var fromTheEnd = Messages.Reverse().SkipWhile(m => m.IsError).ToList();
            var unnamed = fromTheEnd
                .TakeWhile(m => m is { Role: "assistant", EntryId: null, IsError: false, NoReply: false })
                .ToList();
            var answered = Messages.SelectMany(m => m.Tools ?? []).Where(t => t.HasAnswered).Select(t => t.CallId).ToHashSet();
            return Messages.LastOrDefault() is { IsError: true }
                   && fromTheEnd.ElementAtOrDefault(unnamed.Count) is not { Role: "assistant", IsError: false, HasWords: true }
                   && unnamed.Any(m => m.Tools?.Any(t => t.Name is not null && answered.Contains(t.CallId)) == true);
        }
    }

    // A history read in the moment between a reply's end and its keeping lacks the reply: drawn, it would take
    // it off the page.
    public bool DrewAReplyMissingFrom(IReadOnlyList<ChatHistoryMessage> history)
    {
        var kept = history.Select(h => h.MessageId).OfType<string>().ToHashSet();
        return Messages.Any(m =>
            m is { Role: "assistant", EntryId: null, IsError: false, HasWords: true, MessageId: { } drawn }
            && !kept.Contains(drawn));
    }

    private IReadOnlyList<ChatMessageModel> Named(EntryIdsLearned a)
    {
        var named = Named(Messages, a.History);
        return a.Revision == Revision ? WithMissedTurns(named, a.History) : named;
    }

    // Each bubble the history holds takes what the store knows of it — its entry id, the versions it begins,
    // the tools its turn called — and keeps what only the stream showed (reasoning, tool calls drawn as they
    // ran, the page's own send). The page's order and its bubbles stay as they are: two people's turns in a
    // shared topic are drawn in the order they streamed, not the order they were kept, and a bubble drawn
    // twice would leave two with one provider id. A bubble is found by its entry id, a reply by the provider's
    // id the stream grouped it by, a person's message by the id it was sent under, anything else by role and
    // words, nearest after the last found first. A
    // bubble the history does not hold (an error that was only shown) stays as it was. The "No reply" line is
    // the history's alone: it goes, unless the history ends on one.
    private static IReadOnlyList<ChatMessageModel> Named(
        IReadOnlyList<ChatMessageModel> messages, IReadOnlyList<ChatHistoryMessage> history)
    {
        var used = new HashSet<int>();
        var last = -1;
        List<ChatMessageModel> result = [];
        foreach (var message in messages.Where(m => !m.NoReply))
        {
            var at = PlaceIn(history, message, used, last);
            if (at < 0)
            {
                result.Add(message);
                continue;
            }

            used.Add(at);
            last = at;
            result.Add(message with
            {
                // A message that drew no words takes the history's: the line said for a call turned down.
                Content = message.HasWords ? message.Content : history[at].Content,
                IsKept = message.IsKept || (!message.HasWords && !string.IsNullOrWhiteSpace(history[at].Content)),
                EntryId = history[at].EntryId,
                Versions = history[at].Versions,
                VersionsWithin = history[at].VersionsWithin,
                ToolsCalled = history[at].ToolsCalled,
                Model = history[at].Model,
                IsInterrupted = history[at].IsInterrupted,
                ContinuesPrevious = history[at].ContinuesPrevious
            });
        }

        return history.LastOrDefault() is { NoReply: true } noReply ? [.. result, noReply.ToChatMessageModel()] : result;
    }

    // The turns the history holds and the page never drew, which no wire brought here, put in where
    // the history has them: each after the last message before it that the page shows. A person's
    // message the page does not show brings its turn in, with the replies after it that the page does
    // not show either; under one the page shows (this page's own send, or drawn from a resume's buffer, whose
    // reply was over before its wire opened), a reply comes in only by an id no bubble carries, and an error,
    // which is never named, only where the page has told none since. So a reply the page drew and could not
    // name is never drawn twice, and nothing the page shows is taken away or moved.
    private static IReadOnlyList<ChatMessageModel> WithMissedTurns(
        IReadOnlyList<ChatMessageModel> messages, IReadOnlyList<ChatHistoryMessage> history)
    {
        var shown = messages.Select(m => m.EntryId).OfType<string>().ToHashSet();
        var missed = history
            .Select((entry, at) => (Entry: entry, Turn: history.Take(at + 1).LastOrDefault(h => h.Role == "user")))
            .Where(x => x.Entry is { NoReply: false, EntryId: { } id } && !shown.Contains(id)
                        && x.Turn is { EntryId: { } turn }
                        && (!shown.Contains(turn)
                            || x.Entry.Role == "assistant" && !AnswersShown(messages, turn)
                                                           && !(x.Entry.IsError && ToldAnErrorSince(messages, turn))))
            .Select(x => x.Entry)
            .ToHashSet();
        if (missed.Count == 0)
        {
            return messages;
        }

        var result = messages.ToList();
        var insertAt = 0;
        foreach (var entry in history)
        {
            if (entry.EntryId is { } id && shown.Contains(id))
            {
                insertAt = result.FindIndex(m => m.EntryId == id) + 1;
            }
            else if (missed.Contains(entry))
            {
                // Under what the page drew of the same turn and could not name: the calls come before the
                // words they led to.
                if (entry.Role == "assistant")
                {
                    insertAt += result.Skip(insertAt).TakeWhile(m => m is { Role: "assistant", EntryId: null, IsError: false }).Count();
                }

                result.Insert(insertAt++, entry.ToChatMessageModel());
            }
        }

        return result;
    }

    // Whether the page shows any reply under the person's message it named so: one it drew and could
    // not name is still that turn's reply. Words it drew, that is: a call drawn with nothing said is what
    // a page holds of a reply that ended while it was taking it up again, and the reply is still missed.
    private static bool AnswersShown(IReadOnlyList<ChatMessageModel> messages, string turn) =>
        messages.SkipWhile(m => m.EntryId != turn).Skip(1)
            .TakeWhile(m => m.Role != "user")
            .Any(m => m.Role == "assistant" && !m.IsError && (m.EntryId is not null || m.HasWords));

    // Told at the end of the page as it came, which another person's message may stand between.
    private static bool ToldAnErrorSince(IReadOnlyList<ChatMessageModel> messages, string turn) =>
        messages.SkipWhile(m => m.EntryId != turn).Any(m => m.IsError);

    private static int PlaceIn(IReadOnlyList<ChatHistoryMessage> history, ChatMessageModel message, HashSet<int> used, int last)
    {
        var free = Enumerable.Range(0, history.Count).Where(i => !used.Contains(i) && !history[i].NoReply).ToList();
        if (message.EntryId is { } named)
        {
            return free.FirstOrDefault(i => history[i].EntryId == named, -1);
        }

        if (message.IsError)
        {
            return -1;
        }

        // A reply's words are no name: two replies saying "OK" are two replies, so one is found by its id
        // alone.
        if (message.MessageId is not null)
        {
            return free.FirstOrDefault(i => history[i].MessageId == message.MessageId, -1);
        }

        // The same words may have been said before, and this page may not have read that far: a message it holds the
        // send of is found by the send alone, and is in no history until its turn is over.
        if (message.CorrelationId is { } sentAs)
        {
            return free.FirstOrDefault(i => history[i].SentAs == sentAs, -1);
        }

        var same = free.Where(i => history[i].Role == message.Role && history[i].Content == message.Content).ToList();
        return same.FirstOrDefault(i => i > last, same.FirstOrDefault(-1));
    }
}
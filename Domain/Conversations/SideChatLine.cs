using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// What a side chat's turn reads of its main chat ahead of its message: the messages it had not read, and what the
// message is told of the ones that are no message yet.
public sealed record MainChatSince(IReadOnlyList<ChatMessage> Messages, SideChatNote Note);

// What a side chat's line holds of its main chat's: all of it as the side chat was opened, and before each message
// asked since, what went on there meanwhile (CatchUp), a reply still being written included. They are the main chat's
// messages themselves, so the model answers from what the main chat's own knows, and the provider finds its cached
// prompt again. Each is marked as inherited, which is what keeps it from being shown, counted, searched or rewritten in
// the side chat, and keeps its name, by which it is known as read, and the summary it is read through is found.
public static class SideChatLine
{
    public static IReadOnlyList<ChatMessage> Of(IEnumerable<ChatMessage> main) =>
        [.. FailedTurns.LeftOut(main).Select(m =>
        {
            var copy = m.Copied();
            copy.MarkInherited();
            return copy;
        })];

    // running: the reply being written in the main chat, null where none is. Read before the main line is: one that
    // ends between the two is then in both, and read once.
    //
    // What was read is told by name, never by place: a turn is read as it runs and again once it is kept, and the main
    // chat may have been taken back since, where all that follows the last message both hold is new.
    public static MainChatSince CatchUp(
        IReadOnlyList<ChatMessage> side, IReadOnlyList<ChatMessage> main, TurnSoFar? running)
    {
        var line = FailedTurns.LeftOut(main);
        var kept = line.SelectMany(NamesOf).ToHashSet();
        var ended = running is not null
            && running.Finished.Concat(running.UnderWay).Any(m => m.Role != ChatRole.User && isKept(m));
        List<ChatMessage> now = [.. line, .. (running?.Finished ?? []).Where(m => !isKept(m))];

        var inherited = side.Where(m => m.IsInherited()).ToList();
        var read = inherited.SelectMany(NamesOf).ToHashSet();
        var last = now.FindLastIndex(m => NamesOf(m).Any(read.Contains));
        var since = Of(now.Skip(last + 1));
        foreach (var message in since.Where(m => m.GetEntryId() is null))
        {
            message.SetEntryId(Guid.NewGuid().ToString("N"));
        }

        return new MainChatSince(
            since.Count > 0 && side.Any(m => !m.IsInherited()) ? [Heading(), .. since] : since,
            new SideChatNote(
                ReadsMain: true,
                Rewritten: inherited.LastOrDefault() is { } latest
                           && (last < 0 || !NamesOf(latest).Intersect(NamesOf(now[last])).Any()),
                Replying: running is not null && !ended,
                UnderWay: ended ? null : ReplyUnderWay.Told(running?.UnderWay ?? [])));

        bool isKept(ChatMessage message) => NamesOf(message).Any(kept.Contains);
    }

    // Between what was said in the side chat and what went on in the main chat after it: the words are the
    // decoration's (TurnDecoration), and a message of its own since what follows may begin with a reply.
    private static ChatMessage Heading()
    {
        var heading = new ChatMessage(ChatRole.User, []);
        heading.SetEntryId(Guid.NewGuid().ToString("N"));
        heading.MarkInherited();
        heading.MarkMainChatsNews();
        return heading;
    }

    // What a message is known by while its turn runs and once it is kept: the person's by the name its turn gave it, a
    // reply's by its provider's, which it has from the start. Results go by their calls too, since the framework gives
    // all of a turn's one id, and so does a pair the host put in for the model, which has none. A message from before
    // names were given is known by what it says.
    private static IReadOnlyList<string> NamesOf(ChatMessage message)
    {
        IReadOnlyList<string> names =
        [
            .. new[] { message.GetEntryId() }.OfType<string>(),
            .. message.MessageId is { } id && message.Role != ChatRole.Tool
                ? [id]
                : message.Contents.Select(CallOf).OfType<string>().Select(call => $"{message.MessageId}:{call}")
        ];
        return names.Count > 0 ? names : [HistoryEntries.Fingerprint(message)];
    }

    private static string? CallOf(AIContent content) => content switch
    {
        FunctionCallContent call => $"call:{call.CallId}",
        FunctionResultContent result => $"result:{result.CallId}",
        _ => null
    };
}
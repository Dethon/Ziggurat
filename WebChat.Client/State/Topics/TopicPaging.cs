using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.State.Topics;

// Cursor tracking, page appending and deduplication by topic id, kept out of the sidebar
// component so all of it can be tested without rendering anything.
//
// Paging only ever fetches backwards. A topic it has not reached may be held all the same: a push names it, or
// the first page brings it as one of those last written to.
public sealed record TopicPaging
{
    public static readonly TopicPaging Empty = new();

    // Whether this is the ordinary list, in the person's own order (TopicPlace), and not the archive's or a
    // search's, which are by last write.
    public bool Ranked { get; init; } = true;

    // Every topic held, in the list's order: what a badge, a running reply and a waiting question are told by.
    public IReadOnlyList<StoredTopic> Topics { get; private init; } = [];

    // The rows of the list. A topic held from past the cursor is not one yet: the rows between it and the last
    // one fetched are missing, and drawn there it would hide that they are.
    public IReadOnlyList<StoredTopic> Listed { get; private init; } = [];

    public string? Cursor { get; init; }

    // True before the first page, because that is what makes the first fetch happen at all, and
    // false once a page comes back saying the range ended.
    public bool HasMore { get; init; } = true;

    // A page fetched below the cursor. A topic already held keeps one row and the fresher of
    // the two copies, so a row that gained a message after being paged past is not shown twice
    // — and not reverted when the page that left before the push finally lands.
    public TopicPaging AppendPage(IReadOnlyList<StoredTopic> page, string? nextCursor) =>
        (this with { Cursor = nextCursor, HasMore = nextCursor is not null }).Holding(Merge(page, Topics));

    // The first page of a list being started over — a first load, an agent change, or catch-up
    // after an interruption. The cursor goes with the rows it belonged to.
    public static TopicPaging FirstPage(IReadOnlyList<StoredTopic> page, string? nextCursor, bool ranked = true) =>
        (Empty with { Ranked = ranked }).AppendPage(page, nextCursor);

    // A push. A topic already held gains the new copy in place rather than a second row.
    public TopicPaging Upsert(StoredTopic topic) => Holding(Merge([topic], Topics));

    public TopicPaging Insert(StoredTopic topic) =>
        Topics.Any(t => t.TopicId == topic.TopicId) ? this : Upsert(topic);

    public TopicPaging Remove(string topicId) => Holding(Topics.Where(t => t.TopicId != topicId));

    private TopicPaging Holding(IEnumerable<StoredTopic> topics)
    {
        IReadOnlyList<StoredTopic> ordered = Ranked
            ? [.. topics.OrderByDescending(t => t.Place)]
            : [.. topics.OrderByDescending(t => t.LastWriteAt)];
        return this with
        {
            Topics = ordered,
            Listed = Ranked && TopicPlace.Parse(Cursor) is { } last
                ? [.. ordered.Where(t => t.Place.CompareTo(last) >= 0)]
                : ordered
        };
    }

    // Each topic keeps the copy that has seen more of its conversation: the later write, or on
    // the same write the higher message count. A fetched page can be older than a row it lands
    // under — a topic that gained a push during the round trip — so arrival order alone is not
    // freshness. Only a perfect tie falls back to first wins, so whichever side is presumed
    // fresher is passed first. A copy the server has written to beats one it never has: the row a
    // page makes for the conversation it starts is dated by the browser's clock, and a browser ahead
    // of the server kept its empty row over every copy the server sent.
    private static IEnumerable<StoredTopic> Merge(
        IEnumerable<StoredTopic> fresher, IEnumerable<StoredTopic> held) =>
        fresher.Concat(held)
            .GroupBy(t => t.TopicId)
            .Select(copies => copies
                .OrderByDescending(t => t.LastMessageAt is not null)
                .ThenByDescending(t => t.LastWriteAt)
                .ThenByDescending(t => t.MessageCount)
                .First());
}
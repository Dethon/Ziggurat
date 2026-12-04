using System.Globalization;
using Domain.DTOs.WebChat;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// A space's topics paged off its orderings by last write, and searched. Archived is a stretch of the ordering
// below the cutoff plus the whole ordering of those archived by hand (ADR 0024).
public sealed partial class RedisThreadStateStore
{
    public async Task<TopicPage> GetTopicPageAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string? cursor, int pageSize, bool archived = false,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null)
    {
        IReadOnlyList<string> slugs = [spaceSlug, .. alsoSpaces ?? []];
        await Task.WhenAll(slugs.Select(slug => TrimPurgedAsync(viewer.TenantId, agentId, slug)));

        var ranges = slugs.SelectMany(slug => Ranges(viewer.TenantId, agentId, slug, archived)).ToList();
        return await FillPageAsync(
            viewer, filter, cursor, pageSize,
            from => ReadIndexRangesAsync(ranges, from, pageSize),
            member => ReadIndexedTopicAsync(viewer.TenantId, agentId, member.Element.ToString()),
            Cursor);
    }

    // Both ranges at once, deliberately: search is the way into the archive, so a cutoff has no business in it.
    public Task<TopicPage> SearchTopicsAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string query, string? cursor, int pageSize,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null) =>
        FillPageAsync(
            viewer, filter, cursor, pageSize,
            from => _searchDocuments.SearchAsync(viewer.TenantId, agentId, [spaceSlug, .. alsoSpaces ?? []], query, from, pageSize),
            hit => ReadTopicAsync(TopicKey(viewer.TenantId, agentId, hit.ChatId, hit.TopicId)),
            TopicSearchDocuments.CursorFor);

    // A scan of the household's orderings, since nothing else names a slug the household no longer has: the
    // hub asks once as a connection joins its default space, not per page.
    public async Task<IReadOnlyList<string>> SpacesHoldingTopicsAsync(string tenantId)
    {
        // Both of a space's orderings: one whose every topic was archived by hand holds them all the same.
        string[] prefixes = [$"topics@{tenantId}:", $"topics-archived@{tenantId}:"];
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in redis.GetEndPoints())
        {
            await foreach (var key in redis.GetServer(endpoint).KeysAsync(_db.Database, pattern: $"topics*@{tenantId}:*", pageSize: 1000))
            {
                // The pattern's '*' could run past another household's name; the prefixes cannot.
                var name = key.ToString();
                if (prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
                {
                    slugs.Add(name[(name.LastIndexOf(':') + 1)..]);
                }
            }
        }

        return [.. slugs];
    }

    // Whether topics can be searched, the index made if it is missing: the household migration's, once it
    // has moved the documents under their households.
    public Task<bool> EnsureSearchIndexAsync() => _searchDocuments.EnsureIndexAsync();

    // A stretch of one ordering, by score: from From, up to but not including Until.
    private readonly record struct IndexRange(string Key, double From, double Until);

    // The cutoff is subtracted from the current time on every read, so a changed horizon takes effect with no
    // migration or backfill, and the two lists partition a space's topics exactly.
    private IEnumerable<IndexRange> Ranges(string household, string agentId, string spaceSlug, bool archived)
    {
        var index = IndexKey(household, agentId, spaceSlug);
        return archived
            ?
            [
                new IndexRange(index, double.NegativeInfinity, ArchiveCutoff()),
                new IndexRange(
                    ArchivedByHandKey(household, agentId, spaceSlug), double.NegativeInfinity, double.PositiveInfinity)
            ]
            : [new IndexRange(index, ArchiveCutoff(), double.PositiveInfinity)];
    }

    private long ArchiveCutoff() => (time.GetUtcNow() - retention.ArchiveHorizon).ToUnixTimeMilliseconds();

    // Key expiry drops a purged topic's record and leaves its index member below the archive horizon, where
    // nothing reads. The score is last write, so everything below the purge cutoff is expired by definition:
    // one range removal, no scan, no job.
    private Task TrimPurgedAsync(string household, string agentId, string spaceSlug)
    {
        var purged = (time.GetUtcNow() - retention.PurgeHorizon).ToUnixTimeMilliseconds();
        return Task.WhenAll(
            _db.SortedSetRemoveRangeByScoreAsync(
                IndexKey(household, agentId, spaceSlug), double.NegativeInfinity, purged),
            _db.SortedSetRemoveRangeByScoreAsync(
                ArchivedByHandKey(household, agentId, spaceSlug), double.NegativeInfinity, purged));
    }

    // One page of what the viewer may see, read a run at a time until the page is full or the ordering runs
    // out. The end is decided on what the run held, not on what resolved or was shown: a member whose record
    // is gone, or a topic the viewer may not know exists, is one fewer row and not the end of the range. The
    // cursor is the entry the page filled on, so the next page passes over nothing twice.
    private async Task<TopicPage> FillPageAsync<TEntry>(
        TopicViewer viewer,
        TopicFilter? filter,
        string? cursor,
        int pageSize,
        Func<string?, Task<IReadOnlyList<TEntry>>> readRun,
        Func<TEntry, Task<TopicMetadata?>> resolve,
        Func<TEntry, string> cursorOf)
    {
        List<TopicMetadata> shown = [];
        var from = cursor;
        while (pageSize > 0)
        {
            var run = await readRun(from);
            var resolved = await Task.WhenAll(run.Select(resolve));
            foreach (var (entry, topic) in run.Zip(resolved))
            {
                if (topic is not null && viewer.Lists(topic, filter))
                {
                    shown.Add(ArchivedAsItStands(topic).ReadFor(viewer.UserId));
                }

                if (shown.Count == pageSize)
                {
                    return new TopicPage(shown, cursorOf(entry));
                }
            }

            if (run.Count < pageSize)
            {
                break;
            }

            // A run that ends where it began cannot move the page on; ending short beats spinning.
            var next = cursorOf(run[^1]);
            if (next == from)
            {
                break;
            }

            from = next;
        }

        return new TopicPage(shown, null);
    }

    // Past the cutoff its age keeps it archived whatever was done by hand, so the row says nothing of the
    // hand: a way back offered there would bring nothing back.
    private TopicMetadata ArchivedAsItStands(TopicMetadata topic) =>
        topic.ArchivedByHand && LastWriteScore(topic) < ArchiveCutoff() ? topic with { ArchivedByHand = false } : topic;

    // Several stretches read as one: each from the same cursor, merged in the order one sorted set answers
    // (score descending, ties by member descending), so the merged run's cursor is a cursor of each. A topic
    // is in one ordering of one space alone, so no member is read twice.
    private async Task<IReadOnlyList<SortedSetEntry>> ReadIndexRangesAsync(
        IReadOnlyList<IndexRange> ranges, string? cursor, int take)
    {
        if (ranges.Count == 1)
        {
            return await ReadIndexRangeAsync(ranges[0], cursor, take);
        }

        var runs = await Task.WhenAll(ranges.Select(range => ReadIndexRangeAsync(range, cursor, take)));
        return
        [
            .. runs.SelectMany(run => run)
                .OrderByDescending(e => e.Score)
                .ThenByDescending(e => e.Element.ToString(), StringComparer.Ordinal)
                .Take(take)
        ];
    }

    // Keyset paging over the order the structure already holds, so nothing sorts in memory: the next page
    // starts right below the cursor's row.
    private async Task<IReadOnlyList<SortedSetEntry>> ReadIndexRangeAsync(IndexRange range, string? cursor, int take)
    {
        // A cursor can stand above this stretch: it is the merged list's, and the row it names may be one
        // archived by hand yesterday. It has cut nothing off here, and the stretch is read from its own top.
        var from = ParseCursor(cursor);
        var within = from is { } at && at.Score < range.Until ? at.Score : (double?)null;

        // The cursor's own score is read again inclusively, since it may still hold tied rows the page break
        // split off, and what the previous page showed is dropped by member; the over-fetch covers exactly
        // the tied members that may be dropped.
        var served = within is { } score
            ? await _db.SortedSetLengthAsync(range.Key, score, score)
            : 0L;

        var entries = await _db.SortedSetRangeByScoreWithScoresAsync(
            range.Key,
            start: range.From,
            stop: within ?? range.Until,
            exclude: within is null ? Exclude.Stop : Exclude.None,
            order: Order.Descending,
            skip: 0,
            take: take + served);

        // Equal scores order members reverse-lexicographically, so at the cursor's score everything at or
        // above the cursor member has been served already.
        return entries
            .Where(e => from is not { } c
                || e.Score < c.Score
                || string.CompareOrdinal(e.Element.ToString(), c.Member) < 0)
            .Take(take)
            .ToList();
    }

    // Score plus member, because the score alone cannot say where inside a run of tied scores a page ended:
    // two topics written the same millisecond share one.
    private static string Cursor(SortedSetEntry member) =>
        $"{member.Score.ToString(CultureInfo.InvariantCulture)}:{member.Element}";

    private static (double Score, string Member)? ParseCursor(string? cursor)
    {
        if (cursor is null)
        {
            return null;
        }

        // A bare score (a cursor without its member) has an empty member, which skips the whole tied run.
        var separator = cursor.IndexOf(':');
        var scorePart = separator < 0 ? cursor : cursor[..separator];
        return double.TryParse(scorePart, CultureInfo.InvariantCulture, out var score)
            ? (score, separator < 0 ? "" : cursor[(separator + 1)..])
            : null;
    }

    private Task<TopicMetadata?> ReadIndexedTopicAsync(string household, string agentId, string member)
    {
        var separator = member.IndexOf(':');
        return separator > 0 && long.TryParse(member[..separator], out var chatId)
            ? ReadTopicAsync(TopicKey(household, agentId, chatId, member[(separator + 1)..]))
            : Task.FromResult<TopicMetadata?>(null);
    }
}
using System.Globalization;
using System.Text.Json;
using Domain.DTOs.WebChat;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// Archived = the ordering below the cutoff plus the whole archived-by-hand ordering (ADR 0024). The index says
// which topics are in the ordinary list; each person's own order of it is on the topics' records (TopicPlace).
public sealed partial class RedisThreadStateStore
{
    // Read whole and ordered here: no two people's order is the same, so no index holds one. What bounds it is
    // the archive horizon, in one round trip for the members and one for their records.
    public async Task<TopicPage> GetRankedTopicPageAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string? cursor, int pageSize,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null)
    {
        IReadOnlyList<string> slugs = [spaceSlug, .. alsoSpaces ?? []];
        await Task.WhenAll(slugs.Select(slug => TrimPurgedAsync(viewer.TenantId, agentId, slug)));

        var listed = (await ReadRankedAsync(agentId, slugs, viewer)).Where(topic => viewer.Lists(topic, filter)).ToList();
        var below = TopicPlace.Parse(cursor) is { } last
            ? listed.Where(topic => topic.Place.CompareTo(last) < 0).ToList()
            : listed;
        if (below.Count <= pageSize)
        {
            return new TopicPage(below, null);
        }

        var rows = below.Take(pageSize).ToList();
        var newest = cursor is null ? listed.OrderByDescending(topic => topic.LastWriteAt).Take(pageSize) : [];
        return new TopicPage([.. rows.UnionBy(newest, topic => topic.TopicId)], rows[^1].Place.ToString());
    }

    public async Task<TopicMetadata?> MoveTopicAsync(
        string agentId, string spaceSlug, TopicViewer viewer, long chatId, string topicId, string? afterTopicId,
        IReadOnlyList<string>? alsoSpaces = null)
    {
        // Among everything the viewer sees, not what a filter leaves: straight after a row of the whole list is
        // straight after it in every narrowing of it.
        var others = (await ReadRankedAsync(agentId, [spaceSlug, .. alsoSpaces ?? []], viewer))
            .Where(topic => topic.TopicId != topicId)
            .Select(topic => topic.Place)
            .ToList();
        if (TopicPlace.RankStraightAfter(others, afterTopicId) is not { } rank)
        {
            return null;
        }

        var result = await _db.ScriptEvaluateAsync(
            TopicRecordScripts.Rank, [TopicKey(viewer.TenantId, agentId, chatId, topicId)], [viewer.UserId, rank]);
        return result.IsNull ? null : JsonSerializer.Deserialize<TopicMetadata>(result.ToString());
    }

    // The ordinary list as the viewer has ordered it.
    private async Task<IReadOnlyList<TopicMetadata>> ReadRankedAsync(
        string agentId, IReadOnlyList<string> slugs, TopicViewer viewer)
    {
        var members = await Task.WhenAll(slugs
            .SelectMany(slug => Ranges(viewer.TenantId, agentId, slug, archived: false))
            .Select(range => _db.SortedSetRangeByScoreAsync(range.Key, range.From, range.Until, Exclude.Stop)));
        var records = await _db.StringGetAsync(
        [
            .. members.SelectMany(member => member)
                .Select(member => IndexedTopicKey(viewer.TenantId, agentId, member.ToString()))
                .OfType<string>()
                .Select(key => (RedisKey)key)
        ]);
        return
        [
            .. records.Where(record => !record.IsNullOrEmpty)
                .Select(record => JsonSerializer.Deserialize<TopicMetadata>(record.ToString())!)
                .Where(viewer.Sees)
                .Select(topic => topic.ReadFor(viewer.UserId))
                .OrderByDescending(topic => topic.Place)
        ];
    }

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

    // No cutoff: search is the way into the archive.
    public Task<TopicPage> SearchTopicsAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string query, string? cursor, int pageSize,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null) =>
        FillPageAsync(
            viewer, filter, cursor, pageSize,
            from => _searchDocuments.SearchAsync(viewer.TenantId, agentId, [spaceSlug, .. alsoSpaces ?? []], query, from, pageSize),
            hit => ReadTopicAsync(TopicKey(viewer.TenantId, agentId, hit.ChatId, hit.TopicId)),
            TopicSearchDocuments.CursorFor);

    // A key scan, since nothing else names a slug the household no longer has; asked once per connection.
    public async Task<IReadOnlyList<string>> SpacesHoldingTopicsAsync(string tenantId)
    {
        // Both orderings: a space whose every topic was archived by hand has only the second.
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

    // The household migration's, once the documents are under their households.
    public Task<bool> EnsureSearchIndexAsync() => _searchDocuments.EnsureIndexAsync();

    // Until is exclusive.
    private readonly record struct IndexRange(string Key, double From, double Until);

    // The cutoff is taken per read, so a changed horizon needs no migration; the two lists partition a space.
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

    // Expiry drops a purged record but not its index member; scored by last write, everything below the purge
    // cutoff is expired, so one range removal cleans up.
    private Task TrimPurgedAsync(string household, string agentId, string spaceSlug)
    {
        var purged = (time.GetUtcNow() - retention.PurgeHorizon).ToUnixTimeMilliseconds();
        return Task.WhenAll(
            _db.SortedSetRemoveRangeByScoreAsync(
                IndexKey(household, agentId, spaceSlug), double.NegativeInfinity, purged),
            _db.SortedSetRemoveRangeByScoreAsync(
                ArchivedByHandKey(household, agentId, spaceSlug), double.NegativeInfinity, purged));
    }

    // The end is decided on what the run held, not on what resolved or was shown: a gone record or an unseen
    // topic is one fewer row, not the end of the range.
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

    // Past the cutoff its age keeps it archived, so an unarchive offered on the row would do nothing.
    private TopicMetadata ArchivedAsItStands(TopicMetadata topic) =>
        topic.ArchivedByHand && LastWriteScore(topic) < ArchiveCutoff() ? topic with { ArchivedByHand = false } : topic;

    // Merged in a sorted set's own order (score, then member, both descending), so the merged run's cursor is
    // a cursor of each. A topic is in one ordering alone, so no member is read twice.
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

    private async Task<IReadOnlyList<SortedSetEntry>> ReadIndexRangeAsync(IndexRange range, string? cursor, int take)
    {
        // The merged list's cursor may stand above this stretch (its row since archived by hand): then it
        // cuts nothing here.
        var from = ParseCursor(cursor);
        var within = from is { } at && at.Score < range.Until ? at.Score : (double?)null;

        // The cursor's score is read inclusively, since the page break may have split its ties; the over-fetch
        // covers exactly the tied members dropped below.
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

        // Ties order members descending, so at the cursor's score everything at or above its member was served.
        return entries
            .Where(e => from is not { } c
                || e.Score < c.Score
                || string.CompareOrdinal(e.Element.ToString(), c.Member) < 0)
            .Take(take)
            .ToList();
    }

    // Score plus member: two topics written the same millisecond tie.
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

    private Task<TopicMetadata?> ReadIndexedTopicAsync(string household, string agentId, string member) =>
        IndexedTopicKey(household, agentId, member) is { } key
            ? ReadTopicAsync(key)
            : Task.FromResult<TopicMetadata?>(null);

    private static string? IndexedTopicKey(string household, string agentId, string member)
    {
        var separator = member.IndexOf(':');
        return separator > 0 && long.TryParse(member[..separator], out var chatId)
            ? TopicKey(household, agentId, chatId, member[(separator + 1)..])
            : null;
    }
}
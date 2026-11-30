using System.Globalization;
using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// A topic is its household's, and every key that holds one says whose: the record
// `topic@{tenantId}:{agentId}:{chatId}:{topicId}`, the space's ordering `topics@{tenantId}:{agentId}:{slug}`
// (and, of those archived by hand, `topics-archived@{tenantId}:{agentId}:{slug}`)
// and the search document (TopicSearchDocuments). A page, a search and a read by id all name the
// household, so the store can never answer one household with another's topic. The '@' keeps the shape
// apart from the one before households (`topic:{agentId}:...`, `topics:{agentId}:{slug}`), so the
// household migration's pattern for what is still unmoved can never match a household's.
//
// The conversation's pointer to its topic (`topic-of:{agentId}:{chatId}:{threadId}`) is the one key
// with no household in it, deliberately: a conversation's id is the same whichever household holds it,
// and the agent appending to a history knows only that id. Its value names the household beside the
// topic (`{tenantId}:{topicId}`), so the topic a conversation leads to says whose it is, and whoever
// asks by conversation still applies TopicViewer to it. Histories are keyed by conversation too.
//
// A topic recording no household — one a turn acting for nobody opened — is kept under NoHousehold,
// which no viewer is of, so nobody lists or searches it.
public sealed class RedisThreadStateStore(
    IConnectionMultiplexer redis, RetentionSettings retention, TimeProvider time)
    : IThreadStateStore
{
    // Not a household id (those are hex), so no viewer is ever of it.
    public const string NoHousehold = "none";

    private readonly IDatabase _db = redis.GetDatabase();

    // Every key a topic owns carries the same expiry, refreshed on every write, so a purge takes
    // the whole conversation at once rather than in pieces.
    private readonly TimeSpan _expiration = retention.PurgeHorizon;

    private readonly TopicSearchDocuments _searchDocuments = new(redis, retention.PurgeHorizon);

    private const string HistoryPrefix = "agent-key:";

    public async Task DeleteAsync(AgentKey key)
    {
        var history = key.ToString();
        await _db.KeyDeleteAsync([history, VersionsKey(history)]);
    }

    // Beside a conversation's line, under the same name: the versions put aside at each slot, and the
    // mark a running turn holds (IThreadStateStore.MarkTurnInFlightAsync).
    public static string VersionsKey(string historyKey) => $"agent-versions:{Unprefixed(historyKey)}";

    public static string TurnInFlightKey(string historyKey) => $"agent-turn:{Unprefixed(historyKey)}";

    private static string Unprefixed(string historyKey) =>
        historyKey.StartsWith(HistoryPrefix, StringComparison.Ordinal) ? historyKey[HistoryPrefix.Length..] : historyKey;

    public async Task<ConversationHistory> GetConversationAsync(string key)
    {
        var (_, history) = await ReadConversationAsync(key);
        return history;
    }

    private async Task<(RedisValue[] Raw, ConversationHistory History)> ReadConversationAsync(string key)
    {
        var raw = await _db.ListRangeAsync(key);
        var fields = await _db.HashGetAllAsync(VersionsKey(key));
        return (raw, new ConversationHistory(
            [.. raw.Select(v => JsonSerializer.Deserialize<ChatMessage>(v.ToString())!)],
            fields.ToDictionary(f => f.Name.ToString(), f => JsonSerializer.Deserialize<SlotVersions>(f.Value.ToString())!)));
    }

    // Read, decided in Domain, then written only if the line is still the one read and no turn began
    // meanwhile — the same two things checked on the read, checked again inside the transaction.
    public async Task<RewriteOutcome> RewriteAsync(string key, HistoryRewrite rewrite)
    {
        var (raw, history) = await ReadConversationAsync(key);
        if (await _db.KeyExistsAsync(TurnInFlightKey(key)))
        {
            return new RewriteRefused(RewriteRefusal.TurnInFlight);
        }

        var outcome = HistoryRewrite.Apply(history, rewrite, time.GetUtcNow());
        if (outcome is not Rewritten { After: var after })
        {
            return outcome;
        }

        var transaction = _db.CreateTransaction();
        transaction.AddCondition(Condition.ListLengthEqual(key, raw.Length));
        if (raw.Length > 0)
        {
            transaction.AddCondition(Condition.ListIndexEqual(key, raw.Length - 1, raw[^1]));
        }

        transaction.AddCondition(Condition.KeyNotExists(TurnInFlightKey(key)));
        var versionsKey = VersionsKey(key);
        _ = transaction.KeyDeleteAsync([key, versionsKey]);
        if (after.Messages.Count > 0)
        {
            _ = transaction.ListRightPushAsync(key, Serialize(after.Messages));
            _ = transaction.KeyExpireAsync(key, _expiration);
        }

        if (after.Versions.Count > 0)
        {
            _ = transaction.HashSetAsync(versionsKey,
            [
                .. after.Versions.Select(v => new HashEntry(v.Key, JsonSerializer.Serialize(v.Value)))
            ]);
            _ = transaction.KeyExpireAsync(versionsKey, _expiration);
        }

        if (!await transaction.ExecuteAsync())
        {
            return new RewriteRefused(RewriteRefusal.Changed);
        }

        await RestampAsync(key, after.Messages);
        return outcome;
    }

    public async Task MarkTurnInFlightAsync(string key, TimeSpan expiry) =>
        await _db.StringSetAsync(TurnInFlightKey(key), "1", expiry);

    public async Task ClearTurnInFlightAsync(string key) =>
        await _db.KeyDeleteAsync(TurnInFlightKey(key));

    // The topic's record told what the rewritten line holds: its count, every reader's position no
    // further than that, its preview from the last thing said, and what it is found by. Its place in
    // the list is left, since a rewrite is not something said.
    private async Task RestampAsync(string historyKey, IReadOnlyList<ChatMessage> line)
    {
        if (AgentKey.ChatConversationParts(historyKey) is not { } parts
            || await HolderAsync(parts.AgentId, parts.ChatId, parts.ThreadId) is not (var household, var topicId))
        {
            return;
        }

        var result = await _db.ScriptEvaluateAsync(
            _recountScript,
            [TopicKey(household, parts.AgentId, parts.ChatId, topicId)],
            [Shown(line), Snippet(line) ?? "", (long)_expiration.TotalMilliseconds]);
        if (result.IsNull)
        {
            return;
        }

        var topic = JsonSerializer.Deserialize<TopicMetadata>(result.ToString())!;
        await _db.KeyExpireAsync(ConversationKey(parts.AgentId, parts.ChatId, parts.ThreadId), _expiration);
        await _searchDocuments.WriteAsync(topic, wholeText: Text(Readable(line)));
    }

    public async Task<ChatMessage[]?> GetMessagesAsync(string key)
    {
        var values = await _db.ListRangeAsync(key);
        return values.Length == 0
            ? null
            : values.Select(v => JsonSerializer.Deserialize<ChatMessage>(v.ToString())!).ToArray();
    }

    public async Task<long> GetMessageCountAsync(string key)
    {
        return await _db.ListLengthAsync(key);
    }

    public async Task<ChatMessage[]?> GetTailMessagesAsync(string key, int maxCount)
    {
        var values = await _db.ListRangeAsync(key, -maxCount, -1);
        return values.Length == 0
            ? null
            : values.Select(v => JsonSerializer.Deserialize<ChatMessage>(v.ToString())!).ToArray();
    }

    public async Task SetMessagesAsync(string key, ChatMessage[] messages)
    {
        await _db.KeyDeleteAsync(key);
        if (messages.Length == 0)
        {
            return;
        }

        await _db.ListRightPushAsync(key, Serialize(messages));
        await _db.KeyExpireAsync(key, _expiration);
    }

    public async Task AppendMessagesAsync(string key, IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return;
        }

        // The record first, then the line: a page that sees the turn in the history reads its row off
        // the record next, and stamped after the push, a row read in between kept the old preview.
        await StampLastWriteAsync(key, messages);
        await _db.ListRightPushAsync(key, Serialize(messages));
        await _db.KeyExpireAsync(key, _expiration);

        // The versions beside the line live as long as it does.
        await _db.KeyExpireAsync(VersionsKey(key), _expiration);
    }

    public async Task DropTailAsync(string key, int count)
    {
        if (count <= 0 || await GetTailMessagesAsync(key, count) is not { } dropped)
        {
            return;
        }

        await _db.ListTrimAsync(key, 0, -(dropped.Length + 1));
        if (AgentKey.ChatConversationParts(key) is not { } parts
            || await HolderAsync(parts.AgentId, parts.ChatId, parts.ThreadId) is not (var household, var topicId))
        {
            return;
        }

        await _db.ScriptEvaluateAsync(
            _uncountScript, [TopicKey(household, parts.AgentId, parts.ChatId, topicId)], [Shown(dropped)]);
    }

    // Lua numbers are doubles and a WebChat chat id is a 63-bit hash, so the id is noise from
    // the moment the record is decoded. Encoding writes that noise back over the record, after
    // which every read of the topic throws — so the identity fields cross the round trip as the
    // raw text they already were. Matching the quoted field name in the raw JSON is safe: inside
    // a string value its quotes would be escaped.
    private const string KeepWideIds =
        """
        local updated = cjson.encode(topic)
        for _, field in ipairs({'ChatId', 'ThreadId'}) do
            local wide = string.match(json, '"' .. field .. '":(%-?%d+)')
            if wide then
                updated = string.gsub(updated, '"' .. field .. '":[^,}]+', '"' .. field .. '":' .. wide, 1)
            end
        end
        """;

    // The stamp runs on the Agent host while mark-read runs on the channel host, against the same
    // record. Each patches only its own fields, inside Redis, because a whole-record
    // read-modify-write loses the other writer's fields on the designed flow: mark-read fires
    // while the reply is being stamped, and the viewed conversation comes back badged unread.
    private static readonly string _stampScript =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        topic['LastMessageAt'] = ARGV[1]
        topic['LastWriteAt'] = ARGV[1]
        topic['ArchivedByHand'] = false
        if ARGV[2] ~= '' then topic['LastMessageSnippet'] = ARGV[2] end
        topic['MessageCount'] = (topic['MessageCount'] or 0) + tonumber(ARGV[3])
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'PX', ARGV[4])
        return updated
        """;

    // A count taken back, for messages a retry replaced; a read position past what is left is what
    // is left. KEEPTTL: the append that follows stamps the write.
    private static readonly string _uncountScript =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        local count = math.max(0, (topic['MessageCount'] or 0) - tonumber(ARGV[1]))
        topic['MessageCount'] = count
        if (topic['ReadPosition'] or 0) > count then topic['ReadPosition'] = count end
        if type(topic['ReadBy']) == 'table' then
            for person, position in pairs(topic['ReadBy']) do
                if position > count then topic['ReadBy'][person] = count end
            end
        end
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'KEEPTTL')
        """;

    // A line rewritten: what it now holds counted, every position past that brought back to it, and its
    // preview the last thing said on it (none when nothing is).
    private static readonly string _recountScript =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        local count = tonumber(ARGV[1])
        topic['MessageCount'] = count
        if (topic['ReadPosition'] or 0) > count then topic['ReadPosition'] = count end
        if type(topic['ReadBy']) == 'table' then
            for person, position in pairs(topic['ReadBy']) do
                if position > count then topic['ReadBy'][person] = count end
            end
        end
        if ARGV[2] == '' then topic['LastMessageSnippet'] = nil else topic['LastMessageSnippet'] = ARGV[2] end
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'PX', ARGV[3])
        return updated
        """;

    // KEEPTTL, because reading a conversation is not writing to it: a mark-read that reset the
    // clock would keep the record alive months past the history it describes. The reader's own
    // position alone (ReadBy): the shared ReadPosition is what a topic read before was left at.
    private static readonly string _markReadScript =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        if type(topic['ReadBy']) ~= 'table' then topic['ReadBy'] = {} end
        topic['ReadBy'][ARGV[1]] = topic['MessageCount'] or 0
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'KEEPTTL')
        """;

    // Archived by hand, or no longer. KEEPTTL, as it is not a write to the conversation: what is
    // archived is purged when it would have been.
    private static readonly string _archiveScript =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        topic['ArchivedByHand'] = ARGV[1] == '1'
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'KEEPTTL')
        return updated
        """;

    // The topic put in the one of its two orderings that its record, as it stands, says. Read again
    // here rather than taken from the caller: a reply's stamp and an archiving may cross between their
    // records and their orderings, and whichever places last then places what the record ended as, so
    // a topic is never in an ordering its record denies. A caller with no write to place by gives no
    // score, and the topic keeps the one it has.
    private const string PlaceScript =
        """
        local json = redis.call('GET', KEYS[1])
        if not json then return end
        local into, out = KEYS[2], KEYS[3]
        if cjson.decode(json)['ArchivedByHand'] then into, out = out, into end
        local score = ARGV[2]
        if score == '' then
            score = redis.call('ZSCORE', into, ARGV[1]) or redis.call('ZSCORE', out, ARGV[1])
        end
        redis.call('ZREM', out, ARGV[1])
        if score then redis.call('ZADD', into, score, ARGV[1]) end
        """;

    // Every retention decision reads this one value, so it is stamped wherever a topic's history
    // is appended to rather than by the browser's streaming handler alone: a conversation nobody
    // is watching is ordered and retained on the same terms as one that is. The row's preview is
    // written here too, on the same pass, so drawing a row costs no history read.
    private async Task StampLastWriteAsync(string historyKey, IReadOnlyList<ChatMessage> appended)
    {
        if (AgentKey.ChatConversationParts(historyKey) is not { } key)
        {
            return;
        }

        var (agentId, chatId, threadId) = key;

        if (await HolderAsync(agentId, chatId, threadId) is not (var household, var topicId))
        {
            return;
        }

        var result = await _db.ScriptEvaluateAsync(
            _stampScript,
            [TopicKey(household, agentId, chatId, topicId)],
            [
                time.GetUtcNow().ToString("O"),
                Snippet(appended) ?? "",

                // Counted in the same messages a reader is shown, so a badge means what a person
                // would count on screen. The raw list holds tool and system turns too, and one
                // reply with six tool calls would otherwise badge as seven unread.
                Shown(appended),
                (long)_expiration.TotalMilliseconds
            ]);

        if (result.IsNull)
        {
            return;
        }

        var stamped = JsonSerializer.Deserialize<TopicMetadata>(result.ToString())!;
        await _db.KeyExpireAsync(ConversationKey(agentId, chatId, threadId), _expiration);
        await IndexAsync(stamped);

        // What the conversation is searched by grows on the same write that moved it, so it is
        // never a separate thing to remember to maintain.
        await _searchDocuments.WriteAsync(stamped, Text(appended));
    }

    // The messages a reader is shown: what the transcript renders, what a badge counts and what
    // a conversation is searched by are all the same set. Role alone is not enough — a tool-using
    // turn persists assistant-role function calls with nothing to render, and a message carrying
    // only files must still survive, or an image-only message would vanish on reload.
    // A call the person turned down reads as a line of the reply: the turn ends on it with no text,
    // and a transcript of text alone showed the question with nothing under it.
    private static IReadOnlyList<ChatMessage> Readable(IReadOnlyList<ChatMessage> messages) =>
        Transcript.Shown(messages);

    private static string TextOf(ChatMessage message) => Transcript.TextOf(message);

    private static string Text(IEnumerable<ChatMessage> messages) =>
        string.Join(
            ' ',
            messages.Select(TextOf).Where(t => !string.IsNullOrWhiteSpace(t)));

    // Asked of the store rather than told by a browser, because the browser's idea of the count
    // is always one round trip behind: a reply that landed while it was reading would come back
    // as unread on the conversation the person is looking at. The read position is set from the
    // count inside the script, so a stamp landing between a read and this write loses nothing.
    // The record is all it touches: the index score is the last write, which reading is not.
    public async Task MarkTopicReadAsync(string tenantId, string agentId, long chatId, string topicId, string userId)
    {
        await _db.ScriptEvaluateAsync(_markReadScript, [TopicKey(tenantId, agentId, chatId, topicId)], [userId]);
    }

    public async Task<TopicMetadata?> SetTopicArchivedAsync(
        string tenantId, string agentId, long chatId, string topicId, bool archived)
    {
        var result = await _db.ScriptEvaluateAsync(
            _archiveScript, [TopicKey(tenantId, agentId, chatId, topicId)], [archived ? "1" : "0"]);
        if (result.IsNull)
        {
            return null;
        }

        var topic = JsonSerializer.Deserialize<TopicMetadata>(result.ToString())!;
        await PlaceAsync(topic, RedisValue.EmptyString);
        return topic;
    }

    // The last thing said that had anything to say, as text — a reply's markdown read, not shown
    // raw in the list. A message carrying only files leaves the previous preview standing rather
    // than blanking the row.
    private string? Snippet(IEnumerable<ChatMessage> messages)
    {
        var text = messages
            .Select(m => TextOf(m) is var text && text.JsonObjectWords() is { } words ? words : text.MarkdownToPlainText())
            .LastOrDefault(t => !string.IsNullOrWhiteSpace(t));

        return text is null
            ? null
            : text.Length > retention.SnippetLength ? text[..retention.SnippetLength] + "…" : text;
    }

    private static RedisValue[] Serialize(IReadOnlyList<ChatMessage> messages) =>
        messages.Select(m => (RedisValue)JsonSerializer.Serialize(m)).ToArray();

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

    // A stretch of one ordering, by score: from From, up to but not including Until.
    private readonly record struct IndexRange(string Key, double From, double Until);

    // Which stretches a list of a space's topics is. Archived is a position in its ordering, below the
    // cutoff, and beside it the whole ordering of those archived by hand. The cutoff is subtracted from
    // the current time here, so changing the horizon takes effect on the next read with no migration
    // and no backfill, and the two lists partition a space's topics exactly.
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

    // Several stretches read as one: each read from the same cursor, then merged in the order a single
    // sorted set answers — score descending, ties by member descending — so the cursor of the merged
    // run is a cursor of every one of them. A topic is in one ordering of one space alone, so no
    // member is read twice.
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

    // One page of what the viewer may see, read a run of the ordering at a time until the page is
    // full or the ordering runs out. The end is decided on what the run held, not on what resolved
    // or what the viewer was shown: a member whose record is gone, or a topic the viewer may not
    // know exists, is one fewer row and not the end of the range, and counting rows would stop the
    // list short of everything below it. The cursor is the entry the page filled on, so the next
    // page starts right below the last row shown and passes over nothing twice.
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

    // Past the cutoff its age keeps it archived, whatever was done by hand, so the row says nothing of
    // the hand: a way back offered there would bring nothing back.
    private TopicMetadata ArchivedAsItStands(TopicMetadata topic) =>
        topic.ArchivedByHand && LastWriteScore(topic) < ArchiveCutoff() ? topic with { ArchivedByHand = false } : topic;

    // Score plus member, because the score alone cannot say where inside a run of tied scores a
    // page ended: two topics written the same millisecond share one, and an exclusive stop on it
    // would lose whichever tied row the page break split off.
    private static string Cursor(SortedSetEntry member) =>
        $"{member.Score.ToString(CultureInfo.InvariantCulture)}:{member.Element}";

    // The one read path. Members are ordered by last write, so the order the sidebar shows is the
    // order the structure already holds and nothing sorts in memory. Paging is keyset paging over
    // that same order: the cursor is the last row's score and member, and the next page starts
    // right below that row.
    private async Task<IReadOnlyList<SortedSetEntry>> ReadIndexRangeAsync(IndexRange range, string? cursor, int take)
    {
        // A cursor can stand above this stretch: it is the merged list's, and the row it names may be
        // one archived by hand yesterday. Such a one has cut nothing off here, and the stretch is read
        // from its own top, which belongs to the other list and so is left out.
        var from = ParseCursor(cursor);
        var within = from is { } at && at.Score < range.Until ? at.Score : (double?)null;

        // The cursor's own score is read again inclusively — it may still hold tied rows the page
        // break split off — and what the previous page already showed is dropped by member. The
        // over-fetch covers exactly the tied members that may be dropped.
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

        // Equal scores order members reverse-lexicographically, so at the cursor's score
        // everything at or above the cursor member has been served already.
        return entries
            .Where(e => from is not { } c
                || e.Score < c.Score
                || string.CompareOrdinal(e.Element.ToString(), c.Member) < 0)
            .Take(take)
            .ToList();
    }

    private static (double Score, string Member)? ParseCursor(string? cursor)
    {
        if (cursor is null)
        {
            return null;
        }

        // A cursor issued before the member rode along is a bare score; an empty member skips the
        // whole tied run, which is exactly what that cursor always did.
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

    public async Task SaveTopicAsync(TopicMetadata topic, bool keepTtl = false)
    {
        var json = JsonSerializer.Serialize(topic);
        var household = HouseholdOf(topic);
        await _db.StringSetAsync(
            TopicKey(household, topic.AgentId, topic.ChatId, topic.TopicId), json,
            expiry: keepTtl ? null : _expiration, keepTtl: keepTtl);

        // The conversation a history key names, pointing at the topic that owns it. Without it
        // the only way from a conversation back to its topic is a scan of every key in the
        // database, which is the cost this whole area exists to remove.
        await _db.StringSetAsync(
            ConversationKey(topic.AgentId, topic.ChatId, topic.ThreadId), Holder(household, topic.TopicId),
            expiry: keepTtl ? null : _expiration, keepTtl: keepTtl);

        await IndexAsync(topic);
        await _searchDocuments.WriteAsync(topic, keepTtl: keepTtl);
    }

    // Key expiry drops a purged topic's record and leaves its index member behind. Those members
    // sit below the archive horizon where nothing reads, so nothing would ever notice them. The
    // score is last write, which makes everything below the purge cutoff expired by definition:
    // one range removal, no scan, and no job to run it.
    private Task TrimPurgedAsync(string household, string agentId, string spaceSlug)
    {
        var purged = (time.GetUtcNow() - retention.PurgeHorizon).ToUnixTimeMilliseconds();
        return Task.WhenAll(
            _db.SortedSetRemoveRangeByScoreAsync(
                IndexKey(household, agentId, spaceSlug), double.NegativeInfinity, purged),
            _db.SortedSetRemoveRangeByScoreAsync(
                ArchivedByHandKey(household, agentId, spaceSlug), double.NegativeInfinity, purged));
    }

    private Task IndexAsync(TopicMetadata topic) => PlaceAsync(topic, LastWriteScore(topic));

    private Task PlaceAsync(TopicMetadata topic, RedisValue score)
    {
        var household = HouseholdOf(topic);
        return _db.ScriptEvaluateAsync(
            PlaceScript,
            [
                TopicKey(household, topic.AgentId, topic.ChatId, topic.TopicId),
                IndexKey(household, topic.AgentId, topic.SpaceSlug),
                ArchivedByHandKey(household, topic.AgentId, topic.SpaceSlug)
            ],
            [IndexMember(topic), score]);
    }

    public async Task DeleteTopicAsync(string tenantId, string agentId, long chatId, string topicId)
    {
        var topic = await ReadTopicAsync(TopicKey(tenantId, agentId, chatId, topicId));
        await _db.KeyDeleteAsync(TopicKey(tenantId, agentId, chatId, topicId));

        if (topic is not null)
        {
            // The pointer goes only while it still leads here: a conversation is one household's
            // topic, and deleting a record of another's is no reason to cut that one off.
            if (await HolderAsync(agentId, chatId, topic.ThreadId) == (tenantId, topicId))
            {
                await _db.KeyDeleteAsync(ConversationKey(agentId, chatId, topic.ThreadId));
            }

            await _db.SortedSetRemoveAsync(IndexKey(tenantId, agentId, topic.SpaceSlug), IndexMember(topic));
            await _db.SortedSetRemoveAsync(ArchivedByHandKey(tenantId, agentId, topic.SpaceSlug), IndexMember(topic));
            await _searchDocuments.DeleteAsync(topic);
        }
    }

    // Both ranges at once, deliberately: search is the way into the archive, so a cutoff has no
    // business in it.
    public Task<TopicPage> SearchTopicsAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string query, string? cursor, int pageSize,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null) =>
        FillPageAsync(
            viewer, filter, cursor, pageSize,
            from => _searchDocuments.SearchAsync(viewer.TenantId, agentId, [spaceSlug, .. alsoSpaces ?? []], query, from, pageSize),
            hit => ReadTopicAsync(TopicKey(viewer.TenantId, agentId, hit.ChatId, hit.TopicId)),
            TopicSearchDocuments.CursorFor);

    // A scan of the household's orderings, since nothing else names a slug the household no longer
    // has: the hub asks once as a connection joins its default space, not per page.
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

    // Whether topics can be searched, the index made if it is missing: the household migration's,
    // once it has moved the documents under their households.
    public Task<bool> EnsureSearchIndexAsync() => _searchDocuments.EnsureIndexAsync();

    private async Task<TopicMetadata?> ReadTopicAsync(string topicKey)
    {
        var json = await _db.StringGetAsync(topicKey);
        return json.IsNullOrEmpty ? null : JsonSerializer.Deserialize<TopicMetadata>(json.ToString());
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        return await _db.KeyExistsAsync(key);
    }

    public async Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryAsync(string agentId, long chatId, long threadId)
    {
        var conversation = await GetConversationAsync(new AgentKey($"{chatId}:{threadId}", agentId).ToString());
        var messages = conversation.Messages;

        // A turn's format is on its request alone; the answers until the next request are its.
        var formats = new Dictionary<ChatMessage, string?>(ReferenceEqualityComparer.Instance);
        string? format = null;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User)
            {
                format = message.GetResponseFormat()?.Name;
            }

            formats[message] = format;
        }

        var names = new Dictionary<ChatMessage, string>(ReferenceEqualityComparer.Instance);
        foreach (var (index, message) in messages.Index())
        {
            names[message] = HistoryEntries.IdAt(messages, index);
        }

        // Projected from the same set a badge counts, so unread never says more than the
        // transcript shows.
        var readable = Readable(messages);
        var drawn = readable.ToHashSet(_byReference);

        // A turn's tool calls are hidden; the reply they lead to names them, and so does the last of
        // their results when it stands for a reply that said nothing.
        var tools = new Dictionary<ChatMessage, IReadOnlyList<string>>(ReferenceEqualityComparer.Instance);
        List<string> calling = [];

        // Such a reply goes by the id its calls streamed under, so the page that drew them as they ran
        // names its bubble from this one (EntryIdNaming) and rewrites from it are not taken for stale.
        var wordlessIds = new Dictionary<ChatMessage, string?>(ReferenceEqualityComparer.Instance);
        string? callingId = null;
        bool saysSomething(ChatMessage m) => m.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(TextOf(m));
        bool standsForAWordlessReply(ChatMessage m) =>
            m.Role == ChatRole.Tool && drawn.Contains(m) && string.IsNullOrWhiteSpace(TextOf(m));
        foreach (var message in messages)
        {
            calling.AddRange(message.Contents.OfType<FunctionCallContent>().Select(c => BareToolName(c.Name)));
            callingId = message.Contents.OfType<FunctionCallContent>().Any() ? message.MessageId : callingId;
            if (message.Role == ChatRole.User)
            {
                calling.Clear();
            }
            else if (calling.Count > 0 && (saysSomething(message) || standsForAWordlessReply(message)))
            {
                tools[message] = [.. calling.Distinct()];
                calling.Clear();
                if (message.Role == ChatRole.Tool)
                {
                    wordlessIds[message] = callingId;
                }
            }
        }

        // A continued reply is one reply: what followed a Continue is drawn as the rest of the reply it
        // continues (ContinuesPrevious), which is cut off only if the last of it was.
        var continues = Continued(messages);
        var rest = continues
            .GroupBy(x => x.Value, x => x.Key, _byReference)
            .ToDictionary(g => g.Key, g => g.ToList(), _byReference);

        var steps = TranscriptSteps.Of(messages, $"{chatId}:{threadId}");

        var projected = readable
            .Select(m => new ChatHistoryMessage(
                wordlessIds.GetValueOrDefault(m) ?? m.MessageId,
                m.Role == ChatRole.Tool ? ChatRole.Assistant.Value : m.Role.Value,
                TextOf(m),
                m.GetAuthorId(),
                m.GetTimestamp(),
                m.GetAttachments(),
                m.GetSenderId(),
                IsError: m.Role == ChatRole.Assistant && m.IsFailedTurn(),
                ResponseFormat: formats[m],
                EntryId: names[m],
                ToolsCalled: tools.GetValueOrDefault(m),
                Model: m.Role == ChatRole.User ? null : m.GetModel(),
                IsInterrupted: m.IsInterrupted() && !rest.ContainsKey(m)
                               && !(continues.TryGetValue(m, out var root) && !ReferenceEquals(rest[root][^1], m)),
                ContinuesPrevious: continues.ContainsKey(m),
                Steps: steps.GetValueOrDefault(m)?.Before,
                StepsAfter: steps.GetValueOrDefault(m)?.After))
            .ToList();

        return WithVersions(conversation, readable, projected);
    }

    // How many bubbles messages make: what a reader is shown, a reply after a Continue being the rest of
    // the one before it rather than one more.
    private static int Shown(IReadOnlyList<ChatMessage> messages)
    {
        var readable = Readable(messages).ToHashSet(_byReference);
        var continuing = false;
        return messages.Count(m =>
        {
            if (m.Role == ChatRole.User)
            {
                continuing = m.IsContinuation();
            }

            return !(continuing && m.Role == ChatRole.Assistant && !m.IsFailedTurn()) && readable.Contains(m);
        });
    }

    // Each reply read after a Continue, to the reply it continues (the first of a chain of continues).
    private static readonly IEqualityComparer<ChatMessage> _byReference = ReferenceEqualityComparer.Instance;

    private static Dictionary<ChatMessage, ChatMessage> Continued(IReadOnlyList<ChatMessage> messages)
    {
        var continued = new Dictionary<ChatMessage, ChatMessage>(ReferenceEqualityComparer.Instance);
        ChatMessage? reply = null;
        var continuing = false;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.User)
            {
                continuing = message.IsContinuation() && reply is not null;
                reply = continuing ? reply : null;
                continue;
            }

            if (message.Role != ChatRole.Assistant || string.IsNullOrWhiteSpace(TextOf(message)))
            {
                continue;
            }

            // A failed Continue's error is the error it is, and carries nothing on.
            if (message.IsFailedTurn())
            {
                continuing = false;
                continue;
            }

            if (continuing)
            {
                continued[message] = continued.GetValueOrDefault(reply!) ?? reply!;
            }

            reply = message;
        }

        return continued;
    }

    // mcp__timers__timer_set is timer_set to a person.
    private static string BareToolName(string name) =>
        name.LastIndexOf("__", StringComparison.Ordinal) is var at and >= 0 ? name[(at + 2)..] : name;

    // Each slot's versions on the first bubble after it, the one a person flips. A slot ending the line
    // with nothing after it — a reroll stopped or failed — is drawn as a line saying so, carrying them. A
    // slot inside a version put aside is not on the line, and draws nothing.
    private static IReadOnlyList<ChatHistoryMessage> WithVersions(
        ConversationHistory conversation, IReadOnlyList<ChatMessage> readable, List<ChatHistoryMessage> projected)
    {
        var messages = conversation.Messages;
        var shown = readable.Index().ToDictionary(x => x.Item, x => x.Index, _byReference);
        ChatHistoryMessage? noReply = null;
        foreach (var slot in conversation.Versions.Keys)
        {
            var after = slot == HistoryRewrite.Root ? -1 : HistoryEntries.IndexOf(messages, slot);
            if (after is not { } at || conversation.PositionAt(slot) is not { } position)
            {
                continue;
            }

            var versions = new MessageVersions(slot, position.Index, position.Count);
            if (messages.Skip(at + 1).FirstOrDefault(shown.ContainsKey) is { } first)
            {
                projected[shown[first]] = projected[shown[first]] with { Versions = versions };
            }
            else if (at + 1 == messages.Count)
            {
                noReply = new ChatHistoryMessage(
                    null, ChatRole.Assistant.Value, "", null, null, Versions: versions, NoReply: true);
            }
        }

        return noReply is null ? projected : [.. projected, noReply];
    }

    public Task<TopicMetadata?> GetTopicAsync(string tenantId, string agentId, long chatId, string topicId) =>
        ReadTopicAsync(TopicKey(tenantId, agentId, chatId, topicId));

    public async Task<TopicMetadata?> GetTopicByChatIdAndThreadIdAsync(
        string agentId, long chatId, long threadId, CancellationToken ct = default)
    {
        return await HolderAsync(agentId, chatId, threadId) is (var household, var topicId)
            ? await ReadTopicAsync(TopicKey(household, agentId, chatId, topicId))
            : null;
    }

    // Who holds a conversation, as its pointer says. A pointer from before households held the topic
    // id alone, which leads nowhere now: the household migration rewrites it.
    private async Task<(string Household, string TopicId)?> HolderAsync(string agentId, long chatId, long threadId)
    {
        var value = (await _db.StringGetAsync(ConversationKey(agentId, chatId, threadId))).ToString();
        var separator = value.IndexOf(':');
        return separator > 0 ? (value[..separator], value[(separator + 1)..]) : null;
    }

    public static string HouseholdOf(TopicMetadata topic) => topic.TenantId ?? NoHousehold;

    public static string Holder(string household, string topicId) => $"{household}:{topicId}";

    public static string TopicKey(string household, string agentId, long chatId, string topicId)
    {
        return $"topic@{household}:{agentId}:{chatId}:{topicId}";
    }

    public static string ConversationKey(string agentId, long chatId, long threadId)
    {
        return $"topic-of:{agentId}:{chatId}:{threadId}";
    }

    public static string IndexKey(string household, string agentId, string spaceSlug)
    {
        return $"topics@{household}:{agentId}:{spaceSlug}";
    }

    // Beside the space's ordering and scored the same: the topics archived by hand. Each topic is in one
    // of the two. Not a score moved below the cutoff, which a rename would put back, the purge trim take
    // early and a changed horizon undo; nor a mark read past in the one ordering, where a page of the
    // archive would cost every recent topic of the space.
    public static string ArchivedByHandKey(string household, string agentId, string spaceSlug)
    {
        return $"topics-archived@{household}:{agentId}:{spaceSlug}";
    }

    public static string SearchDocumentKey(string household, string agentId, long chatId, string topicId) =>
        TopicSearchDocuments.DocumentKey(household, agentId, chatId, topicId);

    public const string SearchIndexName = TopicSearchDocuments.IndexName;

    private static string IndexMember(TopicMetadata topic)
    {
        return TopicIndexMember.Compose(topic.ChatId, topic.TopicId);
    }

    // Shared with the search documents, so a topic sorts identically in the index and in a
    // search's results.
    internal static double LastWriteScore(TopicMetadata topic)
    {
        return topic.LastWriteAt.ToUnixTimeMilliseconds();
    }
}
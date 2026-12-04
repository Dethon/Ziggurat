namespace Infrastructure.StateManagers;

// A topic's record patched in place, each script touching only its own fields: the stamp runs on the Agent
// host and mark-read on the channel host against the same record, and a whole-record read-modify-write loses
// the other's fields on the designed flow (mark-read fires while the reply is stamped, and the viewed
// conversation comes back badged unread). KEEPTTL where the patch is no write to the conversation.
internal static class TopicRecordScripts
{
    // Lua numbers are doubles and a WebChat chat id is a 63-bit hash, so a decoded id is noise, and encoding
    // writes that noise over the record, after which every read of the topic throws. The identity fields
    // cross as the raw text they were; matching the quoted name is safe, since inside a string value its
    // quotes would be escaped.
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

    public static readonly string Stamp =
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

    // A count taken back, for messages a retry replaced; a read position past what is left is what is left.
    // KEEPTTL: the append that follows stamps the write.
    public static readonly string Uncount =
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
    public static readonly string Recount =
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

    // KEEPTTL: a mark-read that reset the clock would keep the record alive months past the history it
    // describes. The reader's own position alone (ReadBy): the shared ReadPosition is only what topics
    // read before it were left at.
    public static readonly string MarkRead =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        if type(topic['ReadBy']) ~= 'table' then topic['ReadBy'] = {} end
        topic['ReadBy'][ARGV[1]] = topic['MessageCount'] or 0
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'KEEPTTL')
        """;

    // Archived by hand, or no longer. KEEPTTL: what is archived is purged when it would have been.
    public static readonly string Archive =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        topic['ArchivedByHand'] = ARGV[1] == '1'
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'KEEPTTL')
        return updated
        """;

    // The topic put in whichever of its two orderings its record, as it stands, says. Read here rather than
    // taken from the caller: a reply's stamp and an archiving may cross between their records and orderings,
    // and whichever places last places what the record ended as, so a topic is never in an ordering its record
    // denies. An empty score keeps the one the topic has.
    public const string Place =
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
}
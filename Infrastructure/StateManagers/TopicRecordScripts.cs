namespace Infrastructure.StateManagers;

// Each script patches only its own fields: stamp (Agent host) and mark-read (channel host) race on one record,
// and a whole-record read-modify-write would badge the viewed conversation unread, or take back a reply's stamp. KEEPTTL where the patch is
// no write to the conversation.
internal static class TopicRecordScripts
{
    // Lua numbers are doubles and a WebChat chat id is 63 bits: re-encoded, it corrupts the record and every
    // read throws. The ids are copied back as raw text (a quoted name inside a string value is escaped).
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

    // For messages a retry replaced. KEEPTTL: the append that follows stamps the write.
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

    // KEEPTTL, or a read would keep the record alive past its history. ReadPosition is legacy: ReadBy alone.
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

    // KEEPTTL as MarkRead's: putting a topic elsewhere in a list moves no purge date.
    public static readonly string Rank =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        if type(topic['RankBy']) ~= 'table' then topic['RankBy'] = {} end
        topic['RankBy'][ARGV[1]] = ARGV[2]
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'KEEPTTL')
        return updated
        """;

    // One field a person sets: KEEPTTL, since it moves no purge date. The value comes as JSON and is decoded here, so
    // the record keeps it as what it is; an empty one removes the field.
    public static readonly string Set =
        $$"""
        local json = redis.call('GET', KEYS[1])
        if not json then return nil end
        local topic = cjson.decode(json)
        if ARGV[2] == '' then topic[ARGV[1]] = nil else topic[ARGV[1]] = cjson.decode(ARGV[2]) end
        {{KeepWideIds}}
        redis.call('SET', KEYS[1], updated, 'KEEPTTL')
        return updated
        """;

    // The ordering is read off the record here, not taken from the caller: a stamp and an archiving may cross,
    // and whichever places last places what the record ended as. An empty score keeps the current one.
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
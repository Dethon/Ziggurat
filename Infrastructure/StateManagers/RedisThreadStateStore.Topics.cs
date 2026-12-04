using System.Text.Json;
using Domain.Agents;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// A topic's record: saved, stamped by every write to its line, read, archived and deleted, and placed in its
// space's orderings.
public sealed partial class RedisThreadStateStore
{
    public async Task SaveTopicAsync(TopicMetadata topic, bool keepTtl = false)
    {
        var json = JsonSerializer.Serialize(topic);
        var household = HouseholdOf(topic);
        await _db.StringSetAsync(
            TopicKey(household, topic.AgentId, topic.ChatId, topic.TopicId), json,
            expiry: keepTtl ? null : _expiration, keepTtl: keepTtl);

        // Without the pointer, the way from a conversation back to its topic is a scan of every key.
        await _db.StringSetAsync(
            ConversationKey(topic.AgentId, topic.ChatId, topic.ThreadId), Holder(household, topic.TopicId),
            expiry: keepTtl ? null : _expiration, keepTtl: keepTtl);

        await IndexAsync(topic);
        await _searchDocuments.WriteAsync(topic, keepTtl: keepTtl);
    }

    public async Task DeleteTopicAsync(string tenantId, string agentId, long chatId, string topicId)
    {
        var topic = await ReadTopicAsync(TopicKey(tenantId, agentId, chatId, topicId));
        await _db.KeyDeleteAsync(TopicKey(tenantId, agentId, chatId, topicId));

        if (topic is not null)
        {
            // The pointer goes only while it still leads here: deleting another household's record of the
            // conversation is no reason to cut this one off.
            if (await HolderAsync(agentId, chatId, topic.ThreadId) == (tenantId, topicId))
            {
                await _db.KeyDeleteAsync(ConversationKey(agentId, chatId, topic.ThreadId));
            }

            await _db.SortedSetRemoveAsync(IndexKey(tenantId, agentId, topic.SpaceSlug), IndexMember(topic));
            await _db.SortedSetRemoveAsync(ArchivedByHandKey(tenantId, agentId, topic.SpaceSlug), IndexMember(topic));
            await _searchDocuments.DeleteAsync(topic);
        }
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

    // Who holds a conversation, as its pointer says. A pointer holding a bare topic id leads nowhere: the
    // household migration rewrites it.
    private async Task<(string Household, string TopicId)?> HolderAsync(string agentId, long chatId, long threadId)
    {
        var value = (await _db.StringGetAsync(ConversationKey(agentId, chatId, threadId))).ToString();
        var separator = value.IndexOf(':');
        return separator > 0 ? (value[..separator], value[(separator + 1)..]) : null;
    }

    private async Task<TopicMetadata?> ReadTopicAsync(string topicKey)
    {
        var json = await _db.StringGetAsync(topicKey);
        return json.IsNullOrEmpty ? null : JsonSerializer.Deserialize<TopicMetadata>(json.ToString());
    }

    // Every retention decision reads this one value, so it is stamped wherever a history is appended to, not
    // by the browser alone: a conversation nobody watches is ordered and retained on the same terms. The
    // row's preview is written on the same pass, so drawing a row costs no history read, and what the
    // conversation is searched by grows with it.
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
            TopicRecordScripts.Stamp,
            [TopicKey(household, agentId, chatId, topicId)],
            [
                time.GetUtcNow().ToString("O"),
                Snippet(appended) ?? "",

                // Counted in the messages a reader is shown, so a badge means what a person would count on
                // screen: one reply with six tool calls is not seven unread.
                ChatHistoryProjection.Shown(appended),
                (long)_expiration.TotalMilliseconds
            ]);

        if (result.IsNull)
        {
            return;
        }

        var stamped = JsonSerializer.Deserialize<TopicMetadata>(result.ToString())!;
        await _db.KeyExpireAsync(ConversationKey(agentId, chatId, threadId), _expiration);
        await IndexAsync(stamped);
        await _searchDocuments.WriteAsync(stamped, ChatHistoryProjection.Text(appended));
    }

    // The record told what the rewritten line holds: its count, every reader's position no further than that,
    // its preview and what it is found by. Its place in the orderings is left, since a rewrite says nothing.
    private async Task RestampAsync(string historyKey, IReadOnlyList<ChatMessage> line)
    {
        if (AgentKey.ChatConversationParts(historyKey) is not { } parts
            || await HolderAsync(parts.AgentId, parts.ChatId, parts.ThreadId) is not (var household, var topicId))
        {
            return;
        }

        var result = await _db.ScriptEvaluateAsync(
            TopicRecordScripts.Recount,
            [TopicKey(household, parts.AgentId, parts.ChatId, topicId)],
            [ChatHistoryProjection.Shown(line), Snippet(line) ?? "", (long)_expiration.TotalMilliseconds]);
        if (result.IsNull)
        {
            return;
        }

        var topic = JsonSerializer.Deserialize<TopicMetadata>(result.ToString())!;
        await _db.KeyExpireAsync(ConversationKey(parts.AgentId, parts.ChatId, parts.ThreadId), _expiration);
        await _searchDocuments.WriteAsync(
            topic, wholeText: ChatHistoryProjection.Text(ChatHistoryProjection.Readable(line)));
    }

    // The last thing said that had anything to say, as text: a reply's markdown read, not shown raw. A
    // message carrying only files leaves the previous preview standing rather than blanking the row.
    private string? Snippet(IEnumerable<ChatMessage> messages)
    {
        var text = messages
            .Select(m => ChatHistoryProjection.TextOf(m) is var text && text.JsonObjectWords() is { } words
                ? words
                : text.MarkdownToPlainText())
            .LastOrDefault(t => !string.IsNullOrWhiteSpace(t));

        return text is null
            ? null
            : text.Length > retention.SnippetLength ? text[..retention.SnippetLength] + "…" : text;
    }

    // Asked of the store rather than told by a browser, whose count is a round trip behind: a reply landing
    // while it read would come back unread on the conversation the person is looking at. The position is set
    // from the count inside the script, so a stamp landing in between loses nothing. The record is all it
    // touches: the ordering's score is the last write, which reading is not.
    public async Task MarkTopicReadAsync(string tenantId, string agentId, long chatId, string topicId, string userId)
    {
        await _db.ScriptEvaluateAsync(TopicRecordScripts.MarkRead, [TopicKey(tenantId, agentId, chatId, topicId)], [userId]);
    }

    public async Task<TopicMetadata?> SetTopicArchivedAsync(
        string tenantId, string agentId, long chatId, string topicId, bool archived)
    {
        var result = await _db.ScriptEvaluateAsync(
            TopicRecordScripts.Archive, [TopicKey(tenantId, agentId, chatId, topicId)], [archived ? "1" : "0"]);
        if (result.IsNull)
        {
            return null;
        }

        var topic = JsonSerializer.Deserialize<TopicMetadata>(result.ToString())!;
        await PlaceAsync(topic, RedisValue.EmptyString);
        return topic;
    }

    private Task IndexAsync(TopicMetadata topic) => PlaceAsync(topic, LastWriteScore(topic));

    private Task PlaceAsync(TopicMetadata topic, RedisValue score)
    {
        var household = HouseholdOf(topic);
        return _db.ScriptEvaluateAsync(
            TopicRecordScripts.Place,
            [
                TopicKey(household, topic.AgentId, topic.ChatId, topic.TopicId),
                IndexKey(household, topic.AgentId, topic.SpaceSlug),
                ArchivedByHandKey(household, topic.AgentId, topic.SpaceSlug)
            ],
            [IndexMember(topic), score]);
    }
}
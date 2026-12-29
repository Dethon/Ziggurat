using System.Text.Json;
using Domain.Agents;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

public sealed partial class RedisThreadStateStore
{
    public async Task SaveTopicAsync(TopicMetadata topic)
    {
        var json = JsonSerializer.Serialize(topic);
        var household = HouseholdOf(topic);
        await _db.StringSetAsync(
            TopicKey(household, topic.AgentId, topic.ChatId, topic.TopicId), json, _expiration);

        await _db.StringSetAsync(
            ConversationKey(topic.AgentId, topic.ChatId, topic.ThreadId), Holder(household, topic.TopicId), _expiration);

        // Made, or made again: whatever was deleted under this id before, this one is kept.
        await _db.KeyDeleteAsync(DeletedKey(new AgentKey($"{topic.ChatId}:{topic.ThreadId}", topic.AgentId).ToString()));

        await IndexAsync(topic);
        await _searchDocuments.WriteAsync(topic);
    }

    public async Task DeleteTopicAsync(string tenantId, string agentId, long chatId, string topicId)
    {
        var topic = await ReadTopicAsync(TopicKey(tenantId, agentId, chatId, topicId));
        await _db.KeyDeleteAsync(TopicKey(tenantId, agentId, chatId, topicId));

        if (topic is not null)
        {
            if (topic.SideOf is { } parent)
            {
                await _db.SetRemoveAsync(SideChatsKey(tenantId, agentId, parent.TopicId), IndexMember(topic));
            }

            // Only while it still leads here: it may be another household's record of the conversation.
            if (await HolderAsync(agentId, chatId, topic.ThreadId) == (tenantId, topicId))
            {
                await _db.KeyDeleteAsync(ConversationKey(agentId, chatId, topic.ThreadId));
            }

            await _db.SortedSetRemoveAsync(IndexKey(tenantId, agentId, topic.SpaceSlug), IndexMember(topic));
            await _db.SortedSetRemoveAsync(ArchivedByHandKey(tenantId, agentId, topic.SpaceSlug), IndexMember(topic));
            await _searchDocuments.DeleteAsync(topic);
        }
    }

    public async Task<IReadOnlyList<TopicMetadata>> GetSideChatsAsync(string tenantId, string agentId, string topicId)
    {
        var members = await _db.SetMembersAsync(SideChatsKey(tenantId, agentId, topicId));
        var topics = await Task.WhenAll(members.Select(member => ReadIndexedTopicAsync(tenantId, agentId, member.ToString())));
        return [.. topics.OfType<TopicMetadata>().OrderBy(topic => topic.CreatedAt).ThenBy(topic => topic.TopicId, StringComparer.Ordinal)];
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

    // A pre-household pointer (a bare topic id) leads nowhere until the household migration rewrites it.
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

    // On every append, not by the browser: retention reads this value, and a conversation nobody watches is
    // retained on the same terms.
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

    // The orderings stay: a rewrite is no new write.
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

    // A files-only message leaves the previous preview standing.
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

    // The position is the store's count, set inside the script, never the browser's (a round trip behind: a
    // reply landing meanwhile would come back unread). Reading moves no ordering.
    public async Task MarkTopicReadAsync(string tenantId, string agentId, long chatId, string topicId, string userId)
    {
        await _db.ScriptEvaluateAsync(TopicRecordScripts.MarkRead, [TopicKey(tenantId, agentId, chatId, topicId)], [userId]);
    }

    public Task<TopicMetadata?> SetTopicConfigAsync(
        string tenantId, string agentId, long chatId, string topicId, AgentConfigPatch? configPatch) =>
        SetAsync(TopicKey(tenantId, agentId, chatId, topicId), nameof(TopicMetadata.ConfigPatch), configPatch);

    public async Task<TopicMetadata?> SetTopicNameAsync(
        string tenantId, string agentId, long chatId, string topicId, string name) =>
        await SearchedAsync(await SetAsync(TopicKey(tenantId, agentId, chatId, topicId), nameof(TopicMetadata.Name), name));

    public async Task<TopicMetadata?> SetTopicSharedAsync(
        string tenantId, string agentId, long chatId, string topicId, bool shared) =>
        await SearchedAsync(await SetAsync(TopicKey(tenantId, agentId, chatId, topicId), nameof(TopicMetadata.Shared), shared));

    public async Task<TopicMetadata?> SetTopicArchivedAsync(
        string tenantId, string agentId, long chatId, string topicId, bool archived)
    {
        var topic = await SetAsync(TopicKey(tenantId, agentId, chatId, topicId), nameof(TopicMetadata.ArchivedByHand), archived);
        if (topic is not null)
        {
            await PlaceAsync(topic, RedisValue.EmptyString);
        }

        return topic;
    }

    private async Task<TopicMetadata?> SetAsync(string topicKey, string field, object? value)
    {
        var result = await _db.ScriptEvaluateAsync(
            TopicRecordScripts.Set, [topicKey], [field, value is null ? "" : JsonSerializer.Serialize(value)]);
        return result.IsNull ? null : JsonSerializer.Deserialize<TopicMetadata>(result.ToString());
    }

    // What a search finds it by, and as whom, after a change of either.
    private async Task<TopicMetadata?> SearchedAsync(TopicMetadata? topic)
    {
        if (topic is not null)
        {
            await _searchDocuments.WriteAsync(topic, keepTtl: true);
        }

        return topic;
    }

    private Task IndexAsync(TopicMetadata topic) => PlaceAsync(topic, LastWriteScore(topic));

    private async Task PlaceAsync(TopicMetadata topic, RedisValue score)
    {
        var household = HouseholdOf(topic);
        if (topic.SideOf is { } parent)
        {
            var sides = SideChatsKey(household, topic.AgentId, parent.TopicId);
            await _db.SetAddAsync(sides, IndexMember(topic));
            await _db.KeyExpireAsync(sides, _expiration);
            return;
        }

        await _db.ScriptEvaluateAsync(
            TopicRecordScripts.Place,
            [
                TopicKey(household, topic.AgentId, topic.ChatId, topic.TopicId),
                IndexKey(household, topic.AgentId, topic.SpaceSlug),
                ArchivedByHandKey(household, topic.AgentId, topic.SpaceSlug)
            ],
            [IndexMember(topic), score]);
    }
}
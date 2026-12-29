using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;

namespace Infrastructure.StateManagers;

public sealed class NullThreadStateStore : IThreadStateStore
{
    public Task<ConversationHistory> GetConversationAsync(string key) =>
        Task.FromResult(new ConversationHistory([], new Dictionary<string, SlotVersions>()));

    public Task<RewriteOutcome> RewriteAsync(string key, HistoryRewrite rewrite) =>
        Task.FromResult<RewriteOutcome>(new RewriteRefused(RewriteRefusal.NotFound));

    public Task ClearAsync(AgentKey key) => Task.CompletedTask;

    // A store that keeps nothing cannot say a conversation is gone.
    public Task<bool> IsKnownAsync(AgentKey key, CancellationToken ct = default) => Task.FromResult(true);

    public Task MarkTurnInFlightAsync(string key, TimeSpan expiry) => Task.CompletedTask;

    public Task ClearTurnInFlightAsync(string key) => Task.CompletedTask;

    public Task<ChatMessage[]?> GetMessagesAsync(string key) => Task.FromResult<ChatMessage[]?>(null);

    public Task<long> GetMessageCountAsync(string key) => Task.FromResult(0L);

    public Task<ChatMessage[]?> GetTailMessagesAsync(string key, int maxCount) =>
        Task.FromResult<ChatMessage[]?>(null);

    public Task<ChatMessage[]> GetMessagesFromAsync(string key, int index) => Task.FromResult<ChatMessage[]>([]);

    public Task SetMessagesAsync(string key, ChatMessage[] messages) => Task.CompletedTask;

    public Task AppendMessagesAsync(string key, IReadOnlyList<ChatMessage> messages) => Task.CompletedTask;

    public Task<bool> DropTailAsync(string key, int count, int lineLength) => Task.FromResult(true);

    public Task DeleteAsync(AgentKey key) => Task.CompletedTask;

    public Task CopyRunsAsync(AgentKey from, AgentKey to) => Task.CompletedTask;

    public Task BeginAsideAsync(AgentKey main, AgentKey side) => Task.CompletedTask;

    public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => Task.FromResult(false);

    public Task SaveTopicAsync(TopicMetadata topic) => Task.CompletedTask;

    public Task DeleteTopicAsync(string tenantId, string agentId, long chatId, string topicId) => Task.CompletedTask;

    public Task<IReadOnlyList<TopicMetadata>> GetSideChatsAsync(string tenantId, string agentId, string topicId) =>
        Task.FromResult<IReadOnlyList<TopicMetadata>>([]);

    public Task<TopicMetadata?> SetTopicNameAsync(
        string tenantId, string agentId, long chatId, string topicId, string name) => Task.FromResult<TopicMetadata?>(null);

    public Task<TopicMetadata?> SetTopicSharedAsync(
        string tenantId, string agentId, long chatId, string topicId, bool shared) => Task.FromResult<TopicMetadata?>(null);

    public Task<TopicMetadata?> SetTopicArchivedAsync(
        string tenantId, string agentId, long chatId, string topicId, bool archived) => Task.FromResult<TopicMetadata?>(null);

    public Task<TopicMetadata?> SetTopicConfigAsync(
        string tenantId, string agentId, long chatId, string topicId, AgentConfigPatch? configPatch) =>
        Task.FromResult<TopicMetadata?>(null);

    public Task MarkTopicReadAsync(string tenantId, string agentId, long chatId, string topicId, string userId) => Task.CompletedTask;

    public Task<TopicPage> GetRankedTopicPageAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string? cursor, int pageSize,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null)
        => Task.FromResult(new TopicPage([], null));

    public Task<TopicMetadata?> MoveTopicAsync(
        string agentId, string spaceSlug, TopicViewer viewer, long chatId, string topicId, string? afterTopicId,
        IReadOnlyList<string>? alsoSpaces = null) => Task.FromResult<TopicMetadata?>(null);

    public Task<TopicPage> GetTopicPageAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string? cursor, int pageSize, bool archived = false,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null)
        => Task.FromResult(new TopicPage([], null));

    public Task<TopicPage> SearchTopicsAsync(
        string agentId, string spaceSlug, TopicViewer viewer, string query, string? cursor, int pageSize,
        IReadOnlyList<string>? alsoSpaces = null, TopicFilter? filter = null)
        => Task.FromResult(new TopicPage([], null));

    public Task<IReadOnlyList<string>> SpacesHoldingTopicsAsync(string tenantId) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryAsync(string agentId, long chatId, long threadId)
        => Task.FromResult<IReadOnlyList<ChatHistoryMessage>>([]);

    public Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryOutlineAsync(string agentId, long chatId, long threadId)
        => Task.FromResult<IReadOnlyList<ChatHistoryMessage>>([]);

    public Task<IReadOnlyList<EntrySteps>> GetStepsAsync(
        string agentId, long chatId, long threadId, IReadOnlyList<string> entryIds)
        => Task.FromResult<IReadOnlyList<EntrySteps>>([]);

    public Task<ConversationUsage?> GetUsageAsync(string agentId, long chatId, long threadId) =>
        Task.FromResult<ConversationUsage?>(null);

    public Task<TopicMetadata?> GetTopicByChatIdAndThreadIdAsync(
        string agentId, long chatId, long threadId, CancellationToken ct = default)
        => Task.FromResult<TopicMetadata?>(null);

    public Task<TopicMetadata?> GetTopicAsync(string tenantId, string agentId, long chatId, string topicId) =>
        Task.FromResult<TopicMetadata?>(null);
}
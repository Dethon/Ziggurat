using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

public sealed class TopicService(IChatLiveConnection liveConnection) : ITopicService
{
    // Every page's size is the server's to decide, so none is asked for.
    public Task<HubResult<TopicPage>> GetRankedTopicPageAsync(
        string agentId, string spaceSlug, string? cursor = null, TopicFilter? filter = null) =>
        liveConnection.InvokeAsync<TopicPage>(
            "GetRankedTopicPage", agentId, spaceSlug, cursor, filter ?? TopicFilter.Everyone);

    public Task<HubResult<TopicPage>> GetTopicPageAsync(
        string agentId,
        string spaceSlug = SpaceConfig.DefaultSlug,
        string? cursor = null,
        bool archived = false,
        TopicFilter? filter = null) =>
        liveConnection.InvokeAsync<TopicPage>(
            "GetTopicPageFiltered", agentId, spaceSlug, cursor, null, archived, filter ?? TopicFilter.Everyone);

    public Task<HubResult<Nothing>> SaveTopicAsync(TopicMetadata topic, bool isNew = false) =>
        liveConnection.InvokeAsync("SaveTopic", topic, isNew);

    public Task<HubResult<Nothing>> SetTopicSharedAsync(string agentId, long chatId, string topicId, bool shared) =>
        liveConnection.InvokeAsync("SetTopicShared", agentId, chatId, topicId, shared);

    public Task<HubResult<Nothing>> MoveTopicAsync(string agentId, long chatId, string topicId, string? afterTopicId) =>
        liveConnection.InvokeAsync("MoveTopic", agentId, chatId, topicId, afterTopicId);

    public Task<HubResult<Nothing>> SetTopicArchivedAsync(string agentId, long chatId, string topicId, bool archived) =>
        liveConnection.InvokeAsync("SetTopicArchived", agentId, chatId, topicId, archived);

    public Task<HubResult<Nothing>> SetTopicConfigAsync(
        string agentId, long chatId, string topicId, AgentConfigPatch? configPatch) =>
        liveConnection.InvokeAsync("SetTopicConfig", agentId, chatId, topicId, configPatch);

    public Task<HubResult<TopicPage>> SearchTopicsAsync(
        string agentId,
        string query,
        string spaceSlug = SpaceConfig.DefaultSlug,
        string? cursor = null,
        TopicFilter? filter = null) =>
        liveConnection.InvokeAsync<TopicPage>(
            "SearchTopicsFiltered", agentId, query, spaceSlug, cursor, null, filter ?? TopicFilter.Everyone);

    public Task<HubResult<IReadOnlyList<HouseholdMemberName>>> GetHouseholdPeopleAsync() =>
        liveConnection.InvokeAsync<IReadOnlyList<HouseholdMemberName>>("GetHouseholdPeople");

    public Task<HubResult<Nothing>> MarkTopicReadAsync(string agentId, long chatId, string topicId) =>
        liveConnection.InvokeAsync("MarkTopicRead", agentId, chatId, topicId);

    public Task<HubResult<Nothing>> DeleteTopicAsync(string agentId, string topicId, long chatId, long threadId) =>
        liveConnection.InvokeAsync("DeleteTopic", agentId, topicId, chatId, threadId);

    public Task<HubResult<IReadOnlyList<ChatHistoryMessage>>> GetHistoryAsync(
        string agentId, long chatId, long threadId) =>
        liveConnection.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistoryOutline", agentId, chatId, threadId);

    public Task<HubResult<IReadOnlyList<EntrySteps>>> GetStepsAsync(
        string agentId, long chatId, long threadId, IReadOnlyList<string> entryIds) =>
        liveConnection.InvokeAsync<IReadOnlyList<EntrySteps>>("GetSteps", agentId, chatId, threadId, entryIds);

    public Task<HubResult<ConversationUsage>> GetConversationUsageAsync(string agentId, long chatId, long threadId) =>
        liveConnection.InvokeAsync<ConversationUsage>("GetConversationUsage", agentId, chatId, threadId);

    public Task<HubResult<Nothing>> DeleteFromAsync(
        string agentId, string topicId, long chatId, string entryId, string? lastSeen) =>
        liveConnection.InvokeAsync("DeleteFrom", agentId, topicId, chatId, entryId, lastSeen);

    public Task<HubResult<Nothing>> PutAsideFromAsync(
        string agentId, string topicId, long chatId, string entryId, string? lastSeen) =>
        liveConnection.InvokeAsync("PutAsideFrom", agentId, topicId, chatId, entryId, lastSeen);

    public Task<HubResult<Nothing>> EditInPlaceAsync(
        string agentId, string topicId, long chatId, string entryId, string text, string? lastSeen) =>
        liveConnection.InvokeAsync("EditInPlace", agentId, topicId, chatId, entryId, text, lastSeen);

    public Task<HubResult<Nothing>> PutAsideReplyAsync(
        string agentId, string topicId, long chatId, string userEntryId, string? lastSeen) =>
        liveConnection.InvokeAsync("PutAsideReply", agentId, topicId, chatId, userEntryId, lastSeen);

    public Task<HubResult<Nothing>> PutAsideAfterCallAsync(
        string agentId, string topicId, long chatId, string entryId, string callId, string? lastSeen) =>
        liveConnection.InvokeAsync("PutAsideAfterCall", agentId, topicId, chatId, entryId, callId, lastSeen);

    public Task<HubResult<ForkedTopic>> ForkAsync(string agentId, string topicId, long chatId, string entryId) =>
        liveConnection.InvokeAsync<ForkedTopic>("Fork", agentId, topicId, chatId, entryId);

    public Task<HubResult<StartedSideChat>> StartSideChatAsync(
        string agentId, string topicId, long chatId, string sideTopicId, string name,
        IReadOnlyList<AttachmentReference> files) =>
        liveConnection.InvokeAsync<StartedSideChat>(
            "StartSideChat", agentId, topicId, chatId, sideTopicId, name, files);

    public Task<HubResult<TopicPage>> GetSideChatsAsync(string agentId, string topicId, long chatId) =>
        liveConnection.InvokeAsync<TopicPage>("GetSideChats", agentId, topicId, chatId);

    public Task<HubResult<Nothing>> SwitchVersionAsync(
        string agentId, string topicId, long chatId, string slot, int index, string? lastSeen) =>
        liveConnection.InvokeAsync("SwitchVersion", agentId, topicId, chatId, slot, index, lastSeen);

    public Task<HubResult<Nothing>> JoinSpaceAsync(string spaceSlug) =>
        liveConnection.InvokeAsync("JoinSpace", spaceSlug);

    public Task<HubResult<IReadOnlyList<HouseholdSpace>>> GetSpacesAsync() =>
        liveConnection.InvokeAsync<IReadOnlyList<HouseholdSpace>>("GetSpaces");

    public Task<HubResult<IReadOnlyList<SwitcherEntry>>> GetSpacesAndAppsAsync() =>
        liveConnection.InvokeAsync<IReadOnlyList<SwitcherEntry>>("GetSpacesAndApps");
}
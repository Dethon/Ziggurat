using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

public sealed partial class ChatHub
{
    // For installed clients from before TopicFilter: a hub binds every argument.
    public Task<TopicPage> GetTopicPage(
        string agentId,
        string spaceSlug = SpaceConfig.DefaultSlug,
        string? cursor = null,
        int? pageSize = null,
        bool archived = false) =>
        GetTopicPageFiltered(agentId, spaceSlug, cursor, pageSize, archived, TopicFilter.Everyone);

    public async Task<TopicPage> GetTopicPageFiltered(
        string agentId, string spaceSlug, string? cursor, int? pageSize, bool archived, TopicFilter? filter)
    {
        return WithLiveStreams(await threadStore.GetTopicPageAsync(
            agentId, spaceSlug, Viewer, cursor, pageSize ?? retention.PageSize, archived, ListedWith(spaceSlug), filter));
    }

    // The ordinary list in the person's own order (TopicPlace); GetTopicPageFiltered is by last write, which the
    // archive is read by and what is newest is asked by.
    public async Task<TopicPage> GetRankedTopicPage(string agentId, string spaceSlug, string? cursor, TopicFilter? filter) =>
        WithLiveStreams(await threadStore.GetRankedTopicPageAsync(
            agentId, spaceSlug, Viewer, cursor, retention.PageSize, ListedWith(spaceSlug), filter));

    // Searches too: in-flight replies are this process's state, not the store's.
    private TopicPage WithLiveStreams(TopicPage page) => page with
    {
        LiveTopicIds = [.. page.Topics.Select(t => t.TopicId).Where(streamService.IsStreaming)]
    };

    // The client's copy is stale: only the name is taken, and a rename keeps the TTL (only the
    // conversation's own writes extend it). A new topic keeps the model it was begun on; ownership is stamped.
    public async Task SaveTopic(TopicMetadata topic, bool isNew = false)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, topic.AgentId, topic.ChatId, topic.TopicId);
        if (stored is not null)
        {
            RequireMayRenameOrDelete(stored);
            var renamed = await threadStore.SetTopicNameAsync(
                              SignedIn.TenantId, topic.AgentId, topic.ChatId, topic.TopicId, topic.Name)
                          ?? throw new HubException(NoSuchConversation);

            var heardIn = HeardIn(renamed.SpaceSlug);
            await hubSender.SendToTopicAsync(renamed, heardIn, "OnTopicChanged",
                new TopicChangedNotification(TopicChangeType.Updated, renamed.TopicId, renamed, heardIn));
            return;
        }

        // Checked across households: another household's topic over the conversation makes it theirs.
        if (!IsItsOwnConversation(topic.TopicId, topic.ChatId, topic.ThreadId)
            || await threadStore.GetTopicByChatIdAndThreadIdAsync(topic.AgentId, topic.ChatId, topic.ThreadId) is not null)
        {
            throw new HubException(NoSuchConversation);
        }

        await threadStore.SaveTopicAsync(topic with
        {
            OwnerId = SignedIn.UserId,
            TenantId = SignedIn.TenantId,
            Shared = false,
            OwnerName = TurnSender,
            SideOf = null,

            // Its place in every list until somebody moves it, so no browser's clock decides it.
            CreatedAt = beginnings.Next()
        });
    }

    // Gated on seeing: the order is the mover's own. Everyone who sees the topic is told, as of a read, and each
    // page takes its own person's place from it (ReadFor).
    public async Task MoveTopic(string agentId, long chatId, string topicId, string? afterTopicId)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                     ?? throw new HubException(NoSuchConversation);
        RequireSees(stored);

        var heardIn = HeardIn(stored.SpaceSlug);
        var moved = await threadStore.MoveTopicAsync(
                        agentId, heardIn, Viewer, chatId, topicId, afterTopicId, ListedWith(heardIn))
                    ?? throw new HubException(TopicRefusals.ListChanged);
        await hubSender.SendToTopicAsync(moved, heardIn, "OnTopicChanged",
            new TopicChangedNotification(TopicChangeType.Updated, topicId, moved, heardIn));
    }

    // The whole space is told: each page applies TopicViewer to the changed topic.
    public async Task SetTopicShared(string agentId, long chatId, string topicId, bool shared)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                     ?? throw new HubException(NoSuchConversation);
        RequireSees(stored);
        RequireNoSideChat(stored);
        if (!Viewer.Owns(stored))
        {
            throw new HubException("Only the person whose conversation this is can share it or stop sharing it.");
        }

        var changed = await threadStore.SetTopicSharedAsync(SignedIn.TenantId, agentId, chatId, topicId, shared)
                      ?? throw new HubException(NoSuchConversation);
        streamService.AudienceChanged(topicId);
        var heardIn = HeardIn(changed.SpaceSlug);
        await hubSender.SendToGroupAsync(
            TopicAudience.Space(SignedIn.TenantId, heardIn),
            "OnTopicChanged",
            new TopicChangedNotification(TopicChangeType.Updated, topicId, changed, heardIn));
        if (shared)
        {
            streamService.Reshare(topicId);
            return;
        }

        // Told after the topic's change took it from members' pages, so their words land in whatever
        // composer is left on screen.
        var unsharing = streamService.Unshare(topicId, SignedIn.Account);
        if (unsharing.QueueChanged && sessionService.TryGetSession(topicId, out var session) && session is not null)
        {
            await queueNews.TellOrLogAsync(new QueueChange(topicId, session));
        }

        await queueNews.TellUnsharedOrLogAsync(unsharing.Moved.Select(m => (m.Sender, m.Message.CorrelationId)));
    }

    // Archived for everyone, so it is for whoever may delete it. Not mid-reply: the reply's end is a
    // write, which would bring it straight back.
    public async Task SetTopicArchived(string agentId, long chatId, string topicId, bool archived)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                     ?? throw new HubException(NoSuchConversation);
        RequireMayRenameOrDelete(stored);
        RequireNoSideChat(stored);
        if (archived && streamService.IsStreaming(topicId))
        {
            throw new HubException(TopicRefusals.ReplyRunning);
        }

        var changed = await threadStore.SetTopicArchivedAsync(SignedIn.TenantId, agentId, chatId, topicId, archived)
                      ?? throw new HubException(NoSuchConversation);
        var heardIn = HeardIn(changed.SpaceSlug);
        await hubSender.SendToTopicAsync(changed, heardIn, "OnTopicChanged",
            new TopicChangedNotification(TopicChangeType.Updated, topicId, changed, heardIn));
    }

    // The model and effort the conversation runs on, sent by every page with each of its turns. Part of
    // continuing it, so whoever may continue it picks; written beside the agent host's stamps, never over them.
    public async Task SetTopicConfig(string agentId, long chatId, string topicId, AgentConfigPatch? configPatch)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                     ?? throw new HubException(NoSuchConversation);
        RequireMayContinue(stored);

        var pick = configPatch is { Model: null, ReasoningEffort: null } ? null : configPatch;
        var changed = await threadStore.SetTopicConfigAsync(SignedIn.TenantId, agentId, chatId, topicId, pick)
                      ?? throw new HubException(NoSuchConversation);
        var heardIn = HeardIn(changed.SpaceSlug);
        await hubSender.SendToTopicAsync(changed, heardIn, "OnTopicChanged",
            new TopicChangedNotification(TopicChangeType.Updated, topicId, changed, heardIn));
    }

    public Task<TopicPage> SearchTopics(
        string agentId,
        string query,
        string spaceSlug = SpaceConfig.DefaultSlug,
        string? cursor = null,
        int? pageSize = null) =>
        SearchTopicsFiltered(agentId, query, spaceSlug, cursor, pageSize, TopicFilter.Everyone);

    public async Task<TopicPage> SearchTopicsFiltered(
        string agentId, string query, string spaceSlug, string? cursor, int? pageSize, TopicFilter? filter)
    {
        return WithLiveStreams(await threadStore.SearchTopicsAsync(
            agentId, spaceSlug, Viewer, query, cursor, pageSize ?? retention.PageSize, ListedWith(spaceSlug), filter));
    }

    // Gated on seeing, not continuing: read position is per person. The store's count is newer than the browser's.
    public async Task MarkTopicRead(string agentId, long chatId, string topicId)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId);
        RequireSees(stored);
        await threadStore.MarkTopicReadAsync(SignedIn.TenantId, agentId, chatId, topicId, SignedIn.UserId);

        // So the person's other devices clear their badge; each page reads its own person's position (ReadFor).
        if (stored is not null
            && await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId) is { } read)
        {
            var heardIn = HeardIn(read.SpaceSlug);
            await hubSender.SendToTopicAsync(read, heardIn, "OnTopicChanged",
                new TopicChangedNotification(TopicChangeType.Updated, read.TopicId, read, heardIn));
        }
    }

    // Everything at once, for installed clients from before GetHistoryOutline.
    public async Task<IReadOnlyList<ChatHistoryMessage>> GetHistory(string agentId, long chatId, long threadId) =>
        await IsReadableAsync(agentId, chatId, threadId) ? await threadStore.GetHistoryAsync(agentId, chatId, threadId) : [];

    // What a page draws as it opens a conversation; what is inside a reply's group it asks for as the
    // group is opened (GetSteps). A long conversation is nearly all the latter.
    public async Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryOutline(string agentId, long chatId, long threadId) =>
        await IsReadableAsync(agentId, chatId, threadId) ? await threadStore.GetHistoryOutlineAsync(agentId, chatId, threadId) : [];

    public async Task<IReadOnlyList<EntrySteps>> GetSteps(
        string agentId, long chatId, long threadId, IReadOnlyList<string> entryIds) =>
        await IsReadableAsync(agentId, chatId, threadId)
            ? await threadStore.GetStepsAsync(agentId, chatId, threadId, entryIds)
            : [];

    // False for a conversation no topic holds: another channel's, or one unsaved and empty. One held by a
    // topic this person does not see is refused.
    private async Task<bool> IsReadableAsync(string agentId, long chatId, long threadId)
    {
        if (await threadStore.GetTopicByChatIdAndThreadIdAsync(agentId, chatId, threadId) is not { } held)
        {
            return false;
        }

        RequireSees(held);
        return true;
    }

    // What the conversation's requests have cost and what it reads as now, for whoever may read it; none
    // for one nothing was asked of yet, or that no topic holds.
    public async Task<ConversationUsage?> GetConversationUsage(string agentId, long chatId, long threadId)
    {
        return await IsReadableAsync(agentId, chatId, threadId)
            ? await threadStore.GetUsageAsync(agentId, chatId, threadId)
            : null;
    }

    public async Task DeleteTopic(string agentId, string topicId, long chatId, long threadId)
    {
        // Another household's topic over the conversation is held to the same rule, which it fails.
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                     ?? await threadStore.GetTopicByChatIdAndThreadIdAsync(agentId, chatId, threadId);
        RequireMayRenameOrDelete(stored);

        if (stored is not null && (stored.ThreadId != threadId || stored.TopicId != topicId))
        {
            throw new HubException(NoSuchConversation);
        }

        var spaceSlug = stored is not null ? HeardIn(stored.SpaceSlug) : CurrentSpaceSlug ?? SpaceConfig.DefaultSlug;

        // Already gone: announced again. With no topic to say whose it is, only the conversation its own
        // id names is this caller's to delete.
        if (stored is null && !IsItsOwnConversation(topicId, chatId, threadId))
        {
            await TellGoneAsync(topicId, stored, spaceSlug);
            return;
        }

        await RemoveAsync(agentId, topicId, new ConversationIdentity(chatId, threadId), stored, spaceSlug);

        // After the topic is gone, so that a side chat being opened beside it either is among these or finds it gone
        // (StartSideChat). One at a time: a conversation's end is several calls that keep an order.
        foreach (var side in await threadStore.GetSideChatsAsync(SignedIn.TenantId, agentId, topicId))
        {
            await RemoveAsync(agentId, side.TopicId, new ConversationIdentity(side.ChatId, side.ThreadId), side, spaceSlug);
        }
    }

    private async Task RemoveAsync(
        string agentId, string topicId, ConversationIdentity identity, TopicMetadata? stored, string spaceSlug)
    {
        await notificationEmitter.EmitCancelAsync(new ChannelCancelNotification
        {
            ConversationId = identity.ConversationId,
            AgentId = agentId,
            Timestamp = DateTimeOffset.UtcNow
        });

        sessionService.EndSession(topicId);
        streamService.Forget(topicId);
        await approvalService.CancelPendingForTopicAsync(topicId);

        await threadStore.DeleteAsync(new AgentKey(identity.ConversationId, agentId));
        await threadStore.DeleteTopicAsync(SignedIn.TenantId, agentId, identity.ChatId, topicId);

        attachmentService.DeleteConversation(identity.ConversationId);

        // After the store no longer knows it, so the agent's look finds it gone.
        await notificationEmitter.EmitCancelAsync(new ChannelCancelNotification
        {
            ConversationId = identity.ConversationId,
            AgentId = agentId,
            Timestamp = DateTimeOffset.UtcNow,
            ConversationGone = true
        });

        await TellGoneAsync(topicId, stored, spaceSlug);
    }

    // To every page that may hold the row: paging only fetches backwards, so nothing else takes it
    // away. Repeating it for a gone topic makes delete idempotent.
    private Task TellGoneAsync(string topicId, TopicMetadata? stored, string spaceSlug)
    {
        var gone = new TopicChangedNotification(TopicChangeType.Deleted, topicId, SpaceSlug: spaceSlug);
        return stored is null
            ? hubSender.SendToGroupAsync(TopicAudience.Space(SignedIn.TenantId, spaceSlug), "OnTopicChanged", gone)
            : hubSender.SendToTopicAsync(stored, spaceSlug, "OnTopicChanged", gone);
    }
}
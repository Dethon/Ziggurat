using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

// The topic list and each topic's lifecycle: pages, search, save, share, archive, read, history, delete.
public sealed partial class ChatHub
{
    // Most recently written first; the page size is the retention policy's unless the caller names one.
    // Kept for installed clients from before TopicFilter (a hub binds every argument).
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

    // Every page of topics goes through this, searches included: in-flight replies are this process's state.
    private TopicPage WithLiveStreams(TopicPage page) => page with
    {
        LiveTopicIds = [.. page.Topics.Select(t => t.TopicId).Where(streamService.IsStreaming)]
    };

    // The client's copy is always stale, so on an existing topic only the name is taken, and a rename
    // keeps the TTL (only the conversation's own writes extend it). A new topic must be over the
    // conversation its own id names, so saving never adopts another channel's or person's.
    public async Task SaveTopic(TopicMetadata topic, bool isNew = false)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, topic.AgentId, topic.ChatId, topic.TopicId);
        if (stored is not null)
        {
            RequireMayRenameOrDelete(stored);
            var renamed = stored with { Name = topic.Name };
            await threadStore.SaveTopicAsync(renamed, keepTtl: true);

            // Told to whoever may have it on screen: members, the owner's other devices, whoever sees all.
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
            OwnerName = TurnSender
        });
    }

    // The owner's alone. The whole space is told: whoever could not see it now can, and on unsharing
    // their list lets it go (TopicViewer, in the client too).
    public async Task SetTopicShared(string agentId, long chatId, string topicId, bool shared)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                     ?? throw new HubException(NoSuchConversation);
        RequireSees(stored);
        if (!Viewer.Owns(stored))
        {
            throw new HubException("Only the person whose conversation this is can share it or stop sharing it.");
        }

        var changed = stored with { Shared = shared };
        await threadStore.SaveTopicAsync(changed, keepTtl: true);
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

    // Archived for everyone who lists it, so it is for whoever may delete it. Not while a reply is
    // written: the reply's end is a write, which would bring it straight back.
    public async Task SetTopicArchived(string agentId, long chatId, string topicId, bool archived)
    {
        var stored = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                     ?? throw new HubException(NoSuchConversation);
        RequireMayRenameOrDelete(stored);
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

    // On the server, so it covers pages and archive the client never loaded. Kept for installed clients
    // from before TopicFilter.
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

    // Read state is the store's to work out: its count is newer than anything the browser holds. Gated on
    // seeing, not continuing: a sees-all reader marks another's private topic read for themselves alone.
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

    // A conversation no topic holds is another channel's, or unsaved and empty.
    public async Task<IReadOnlyList<ChatHistoryMessage>> GetHistory(string agentId, long chatId, long threadId)
    {
        var held = await threadStore.GetTopicByChatIdAndThreadIdAsync(agentId, chatId, threadId);
        if (held is null)
        {
            return [];
        }

        RequireSees(held);
        return await threadStore.GetHistoryAsync(agentId, chatId, threadId);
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
        var notification = new TopicChangedNotification(TopicChangeType.Deleted, topicId, SpaceSlug: spaceSlug);

        // Already gone: said again, and with no topic to say whose it is, only the conversation its own id
        // names is this chat's to delete.
        if (stored is null && !IsItsOwnConversation(topicId, chatId, threadId))
        {
            await hubSender.SendToGroupAsync(TopicAudience.Space(SignedIn.TenantId, spaceSlug), "OnTopicChanged", notification);
            return;
        }

        var identity = new ConversationIdentity(chatId, threadId);
        await notificationEmitter.EmitCancelAsync(new ChannelCancelNotification
        {
            ConversationId = identity.ConversationId,
            AgentId = agentId,
            Timestamp = DateTimeOffset.UtcNow
        });

        sessionService.EndSession(topicId);
        streamService.Forget(topicId);
        await approvalService.CancelPendingApprovalsForTopicAsync(topicId);

        await threadStore.DeleteAsync(new AgentKey(identity.ConversationId, agentId));
        await threadStore.DeleteTopicAsync(SignedIn.TenantId, agentId, chatId, topicId);

        attachmentService.DeleteConversation(identity.ConversationId);

        // To every page that may hold the row, not just this caller: paging only fetches backwards, so
        // nothing else would ever take it away. Repeating it for a gone topic is what makes delete idempotent.
        await (stored is null
            ? hubSender.SendToGroupAsync(TopicAudience.Space(SignedIn.TenantId, spaceSlug), "OnTopicChanged", notification)
            : hubSender.SendToTopicAsync(stored, spaceSlug, "OnTopicChanged", notification));
    }
}
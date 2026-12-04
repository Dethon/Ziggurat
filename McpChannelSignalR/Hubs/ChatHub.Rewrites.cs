using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;

namespace McpChannelSignalR.Hubs;

// Rewriting a conversation's line in place (HistoryRewrite, chat-hub.md "Rewrites"), and forking it.
public sealed partial class ChatHub
{
    // The message and everything after it on the line leave the conversation; on a reply, its whole turn.
    public async Task DeleteFrom(string agentId, string topicId, long chatId, string entryId, string? lastSeen)
    {
        var (topic, key) = await RewritableAsync(agentId, topicId, chatId);
        await RewriteAsync(topic, key, new CutFrom(entryId, lastSeen));
    }

    // Before an edit's re-run: the message and what followed are kept as a version, the line ends before it.
    public async Task PutAsideFrom(string agentId, string topicId, long chatId, string entryId, string? lastSeen)
    {
        var (topic, key) = await RewritableAsync(agentId, topicId, chatId);
        await RewriteAsync(topic, key, new PutAsideFrom(entryId, lastSeen));
    }

    // A message or a reply corrected in place, no turn run; the old line is kept as a version.
    public async Task EditInPlace(string agentId, string topicId, long chatId, string entryId, string text, string? lastSeen)
    {
        var (topic, key) = await RewritableAsync(agentId, topicId, chatId);
        await RewriteAsync(topic, key, new EditInPlace(entryId, text, lastSeen));
    }

    // Before a reroll (SendRerun): the reply is kept as a version, the line ends on the message.
    public async Task PutAsideReply(string agentId, string topicId, long chatId, string userEntryId, string? lastSeen)
    {
        var (topic, key) = await RewritableAsync(agentId, topicId, chatId);
        await RewriteAsync(topic, key, new PutAsideReply(userEntryId, lastSeen));
    }

    // By the version's place in the order a person flips through them.
    public async Task SwitchVersion(string agentId, string topicId, long chatId, string slot, int index, string? lastSeen)
    {
        var (topic, key) = await RewritableAsync(agentId, topicId, chatId);
        await RewriteAsync(topic, key, new SwitchVersion(slot, index, lastSeen));
    }

    // A new private topic of the forker's holding the line up to the entry (HistoryFork), files copied.
    // Seeing is enough: a sees-all reader and a mirrored topic fork like any other.
    public async Task<ForkedTopic> Fork(string agentId, string topicId, long chatId, string entryId)
    {
        var source = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                     ?? throw new HubException(NoSuchConversation);
        RequireSees(source);
        var from = new AgentKey(new ConversationIdentity(source.ChatId, source.ThreadId).ConversationId, agentId);
        var fork = HistoryFork.Of(await threadStore.GetMessagesAsync(from.ToString()) ?? [], entryId)
                   ?? throw new HubException(TopicRefusals.Changed);

        var forkId = ConversationIdGenerator.NewTopicId();
        var identity = ConversationIdGenerator.CreateFor(forkId);
        var to = new AgentKey(identity.ConversationId, agentId);
        var topic = new TopicMetadata(
            forkId, identity.ChatId, identity.ThreadId, agentId, $"{source.Name} (fork)", DateTimeOffset.UtcNow, null,
            source.SpaceSlug, OwnerId: SignedIn.UserId, TenantId: SignedIn.TenantId, Shared: false, OwnerName: TurnSender);
        await threadStore.SaveTopicAsync(topic);

        var copied = new List<ChatMessage>();
        foreach (var message in fork.Messages)
        {
            copied.Add(await WithOwnFilesAsync(message, to, source.SpaceSlug));
        }

        if (copied.Count > 0)
        {
            await threadStore.AppendMessagesAsync(to.ToString(), copied);
        }

        await threadStore.MarkTopicReadAsync(SignedIn.TenantId, agentId, identity.ChatId, forkId, SignedIn.UserId);
        return new ForkedTopic(
            await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, identity.ChatId, forkId) ?? topic, fork.ComposerText);
    }

    // Copied only when this store holds them all; another channel's (a Telegram photo) keeps its
    // reference. Sandbox paths are the household's, not the conversation's, so they stay as they are.
    private async Task<ChatMessage> WithOwnFilesAsync(ChatMessage message, AgentKey to, string spaceSlug)
    {
        if (message.GetAttachments() is not { Count: > 0 } attachments)
        {
            return message;
        }

        var copies = new List<AttachmentReference>();
        foreach (var attachment in attachments)
        {
            if (await attachmentService.CopyAsync(attachment.Id, to, spaceSlug, Context.ConnectionAborted) is not { } copy)
            {
                return message;
            }

            copies.Add(copy);
        }

        message.SetAttachments(copies);
        message.SetAttachmentChannelId(ChannelIds.SignalR);
        message.SetAttachmentHouseholdId(null);
        return message;
    }

    // One this person may write in, no other channel mirrors, and no reply is being written to.
    private async Task<(TopicMetadata Topic, string Key)> RewritableAsync(string agentId, string topicId, long chatId)
    {
        var topic = await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
                    ?? throw new HubException(NoSuchConversation);
        RequireMayContinue(topic);
        if (streamService.IsStreaming(topicId))
        {
            throw new HubException(TopicRefusals.ReplyRunning);
        }

        var key = new AgentKey(new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId, agentId).ToString();
        if (TopicMirrors.IsMirrored(topic, await threadStore.GetMessagesAsync(key) ?? []))
        {
            throw new HubException(TopicRefusals.Mirrored);
        }

        return (topic, key);
    }

    private async Task RewriteAsync(TopicMetadata topic, string key, HistoryRewrite rewrite)
    {
        switch (await threadStore.RewriteAsync(key, rewrite))
        {
            case RewriteRefused { Reason: RewriteRefusal.TurnInFlight }:
                throw new HubException(TopicRefusals.ReplyRunning);
            case RewriteRefused { Reason: RewriteRefusal.NotRerunnable }:
                throw new HubException(TopicRefusals.NotRerunnable);
            case RewriteRefused:
                throw new HubException(TopicRefusals.Changed);
            case Rewritten rewritten:
                attachmentService.Delete(rewritten.AttachmentsNoLongerHeld());
                var spaceSlug = HeardIn(topic.SpaceSlug);
                await hubSender.SendToTopicAsync(
                    topic, spaceSlug, "OnHistoryChanged", new HistoryChangedNotification(topic.TopicId, spaceSlug));
                break;
        }
    }
}
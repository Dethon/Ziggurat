using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;

namespace McpChannelSignalR.Hubs;

public sealed partial class ChatHub
{
    // Opens a side chat beside a conversation, private to its opener: seeing the conversation is enough, as for a fork.
    // sideTopicId is the page's own, so one asked for again after a lost answer is the same side chat. files: what the
    // main chat's composer held, copied, since a message names only its own conversation's.
    public async Task<StartedSideChat> StartSideChat(
        string agentId, string topicId, long chatId, string sideTopicId, string name,
        IReadOnlyList<AttachmentReference>? files, [FromServices] IApprovalWaivers waivers)
    {
        var main = await StoredTopicAsync(agentId, chatId, topicId);
        RequireSees(main);
        RequireNoSideChat(main);
        var beside = new ConversationIdentity(main.ChatId, main.ThreadId);
        if (NamesAnotherConversationsFile(beside, files))
        {
            throw new HubException(TopicRefusals.NotYourFiles);
        }

        var identity = ConversationIdGenerator.CreateFor(sideTopicId);
        var held = await threadStore.GetTopicByChatIdAndThreadIdAsync(agentId, identity.ChatId, identity.ThreadId);
        if (held is not null && (held.TopicId != sideTopicId || !Viewer.Owns(held) || held.SideOf?.TopicId != topicId))
        {
            throw new HubException(NoSuchConversation);
        }

        var side = held ?? new TopicMetadata(
            sideTopicId, identity.ChatId, identity.ThreadId, agentId, name, beginnings.Next(), null,
            main.SpaceSlug, OwnerId: SignedIn.UserId, TenantId: SignedIn.TenantId, Shared: false, OwnerName: TurnSender,
            ConfigPatch: main.ConfigPatch, SideOf: new SideChatOf(topicId, beside.ConversationId));
        if (held is null)
        {
            await threadStore.SaveTopicAsync(side);
        }

        // Deleted meanwhile, it took every side chat it knew of with it (DeleteTopic).
        if (await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId) is null)
        {
            await threadStore.DeleteTopicAsync(SignedIn.TenantId, agentId, identity.ChatId, sideTopicId);
            throw new HubException(NoSuchConversation);
        }

        var to = new AgentKey(identity.ConversationId, agentId);
        await threadStore.BeginAsideAsync(new AgentKey(beside.ConversationId, agentId), to);
        if (await waivers.IsWaivedAsync(beside.ConversationId, SignedIn.Account, Context.ConnectionAborted))
        {
            await waivers.SetAsync(identity.ConversationId, SignedIn.Account, waived: true, CancellationToken.None);
        }

        var copies = await Task.WhenAll((files ?? [])
            .Select(file => attachmentService.CopyAsync(file.Id, to, main.SpaceSlug, Context.ConnectionAborted)));
        var heardIn = HeardIn(main.SpaceSlug);
        await hubSender.SendToTopicAsync(side, heardIn, "OnTopicChanged",
            new TopicChangedNotification(TopicChangeType.Created, sideTopicId, side, heardIn));
        return new StartedSideChat(side, [.. copies.OfType<AttachmentReference>()]);
    }

    public async Task<TopicPage> GetSideChats(string agentId, string topicId, long chatId)
    {
        RequireSees(await StoredTopicAsync(agentId, chatId, topicId));
        var sides = await threadStore.GetSideChatsAsync(SignedIn.TenantId, agentId, topicId);
        return WithLiveStreams(new TopicPage([.. sides.Where(Viewer.Sees).Select(side => side.ReadFor(SignedIn.UserId))], null));
    }

    private static void RequireNoSideChat(TopicMetadata topic)
    {
        if (topic.SideOf is not null)
        {
            throw new HubException(TopicRefusals.SideChat);
        }
    }

    // What a message sent in a side chat is told of the main chat; null in any other conversation. A person who no
    // longer sees the main chat goes on in what they opened beside it, and hears nothing more of it.
    private async Task<SideChatNote?> MainChatsNewsAsync(ChannelSession session, TurnMessage turn)
    {
        if (await threadStore.TopicOfAsync(session) is not { SideOf: { } beside }
            || ConversationIdentity.Parse(beside.ConversationId) is not { } identity)
        {
            return null;
        }

        var main = await threadStore.GetTopicByChatIdAndThreadIdAsync(session.AgentId, identity.ChatId, identity.ThreadId);
        if (main is null || !Viewer.Sees(main))
        {
            return new SideChatNote(null, null, false);
        }

        // Before the history: a reply that ends between the two is then in both, and told once.
        var running = streamService.GetStreamState(main.TopicId)?.BufferedMessages;
        return MainChatNews.Since(
            await lineOf(beside.ConversationId),
            SideChatLine.ReadThrough(await lineOf(session.Identity.ConversationId), turn.RerunOf),
            running);

        async Task<IReadOnlyList<ChatMessage>> lineOf(string conversationId) =>
            await threadStore.GetMessagesAsync(new AgentKey(conversationId, session.AgentId).ToString()) ?? [];
    }
}
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using Domain.Security;
using Mcp.Hosting;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Internal;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

// The WebChat hub. Its public methods are the wire API installed pages bind by name: never rename or re-sign one.
//   ChatHub.cs              the connection's person, space and the topic-visibility guards
//   ChatHub.Household.cs    the household's agents, spaces and people
//   ChatHub.Attachments.cs  composer limits, file tickets, and whose a named file is
//   ChatHub.Send.cs         sending a turn, following and resuming its stream
//   ChatHub.Queue.cs        the queue behind a running reply, steering and stop
//   ChatHub.Topics.cs       the topic list and each topic's save, move, share, archive, read and delete
//   ChatHub.SideChats.cs    opening a conversation's side chats, listing them, and whether a message was sent in one
//   ChatHub.Rewrites.cs     in-place edits of a conversation's line, and forks
//   ChatHub.Approvals.cs    approvals, the model's questions, alerts and push subscriptions
public sealed partial class ChatHub(
    SessionService sessionService,
    StreamService streamService,
    ApprovalService approvalService,
    ChannelNotificationEmitter notificationEmitter,
    IAgentCatalog catalog,
    IThreadStateStore threadStore,
    IPushSubscriptionStore pushSubscriptionStore,
    AttachmentService attachmentService,
    IHubNotificationSender hubSender,
    RetentionSettings retention,
    DictationSettings dictationSettings,
    VoiceModeSettings voiceModeSettings,
    SpeechAvailability speech,
    PersonTurns turns,
    QueueNews queueNews,
    RecentSends recentSends,
    TopicBeginnings beginnings,
    IHouseholdConfiguration households,
    ILogger<ChatHub> logger) : Hub
{
    private readonly HouseholdAgentCatalogue _agents = new(households, catalog);

    // Unvouched: signed out since, or the accounts service unreachable just now.
    private const string UnvouchedSpacesError = "This household's spaces could not be read right now.";

    private const string UnvouchedAgentsError = "This household's agents could not be read right now.";

    private const string UnvouchedPeopleError = "This household's people could not be read right now.";

    // Stamped by SignedInConnectionFilter, which admits no call without it.
    internal const string AccountItem = "Account";

    internal const string DisplayNameItem = "DisplayName";

    // Set by JoinSpace; ListedWith is the removed spaces whose topics the joined space lists.
    private const string SpaceSlugItem = "SpaceSlug";
    private const string HouseholdSpacesItem = "HouseholdSpaces";
    private const string ListedWithItem = "ListedWith";

    private const string NoSuchConversation = TopicRefusals.NoSuchConversation;

    private const string ReadOnlyConversation = "Only the person whose conversation this is can change it until they share it.";

    private const string OwnersConversation = "Only the person whose conversation this is can rename, archive or delete it.";

    // Also another household's: naming one tells nothing.
    private const string NoSuchSpace = "No such space.";

    private string? CurrentSpaceSlug =>
        Context.Items.TryGetValue(SpaceSlugItem, out var slug) ? slug as string : null;

    // Kept from JoinSpace, so a page costs no configuration read.
    private IReadOnlyList<HouseholdSpace>? JoinedHouseholdSpaces =>
        Context.Items.TryGetValue(HouseholdSpacesItem, out var spaces) ? spaces as IReadOnlyList<HouseholdSpace> : null;

    private IReadOnlyList<string> ListedWith(string spaceSlug) =>
        spaceSlug == CurrentSpaceSlug && Context.Items.TryGetValue(ListedWithItem, out var slugs) && slugs is IReadOnlyList<string> listed
            ? listed
            : [];

    // A removed space's topics are heard in the default space that lists them: nobody can join a removed one.
    private string HeardIn(string topicSlug) =>
        JoinedHouseholdSpaces is { } spaces ? SpaceListing.ShownIn(topicSlug, spaces) : topicSlug;

    private ForwardedAccount SignedIn => (ForwardedAccount)Context.Items[AccountItem]!;

    private TopicViewer Viewer => SignedIn.Viewer;

    private string TurnSender => Context.Items.TryGetValue(DisplayNameItem, out var name) && name is string { Length: > 0 } shown
        ? shown
        : SignedIn.UserId;

    // Captured now: the turn may be sent and vouched for after this call is over.
    private SenderSnapshot SenderOf(string topicId, ChannelSession session) =>
        SenderSnapshot.Of(SignedIn, TurnSender, topicId, session);

    // Liveness probe on foreground: a backgrounded mobile connection can report Connected over a dead socket.
    public bool Ping() => true;

    public async Task<bool> StartSession(string agentId, string topicId, long chatId, long threadId, string? topicName = null)
    {
        var held = await threadStore.GetTopicByChatIdAndThreadIdAsync(agentId, chatId, threadId);
        var mayOpen = held is null
            ? IsItsOwnConversation(topicId, chatId, threadId)
            : held.TopicId == topicId && Viewer.Sees(held);
        return mayOpen && sessionService.StartSession(topicId, agentId, chatId, threadId, CurrentSpaceSlug, topicName);
    }

    // An unheld conversation opens only under the topic whose id names it: another channel's is read by nobody.
    private static bool IsItsOwnConversation(string topicId, long chatId, long threadId) =>
        ConversationIdGenerator.CreateFor(topicId) == new ConversationIdentity(chatId, threadId);

    private void RequireSees(TopicMetadata? topic)
    {
        if (topic is not null && !Viewer.Sees(topic))
        {
            throw new HubException(NoSuchConversation);
        }
    }

    private void RequireMayContinue(TopicMetadata? topic)
    {
        RequireSees(topic);
        if (topic is not null && !Viewer.MayContinue(topic))
        {
            throw new HubException(ReadOnlyConversation);
        }
    }

    private void RequireMayRenameOrDelete(TopicMetadata? topic)
    {
        RequireMayContinue(topic);
        if (topic is not null && !Viewer.MayRenameOrDelete(topic))
        {
            throw new HubException(OwnersConversation);
        }
    }

    // A session no topic holds is an unsaved topic whose id only its opener knows, so a null topic passes.
    private Task<ChannelSession?> SessionToReadAsync(string topicId) => SessionHeldToAsync(topicId, RequireSees);

    private Task<ChannelSession?> SessionToContinueAsync(string topicId) => SessionHeldToAsync(topicId, RequireMayContinue);

    // A page saves a conversation before it sends anything in it, so one no topic holds was deleted, and its turn would
    // run in nobody's list. No session either: it went with the topic, unless a page still showing a copy opened another.
    private Task<ChannelSession?> SessionToSendInAsync(string topicId) =>
        SessionHeldToAsync(topicId, topic => RequireMayContinue(topic ?? throw new HubException(NoSuchConversation)));

    // For what follows at once on the answer, the whole reply so far or their words run in the conversation: an unshare
    // made while their right was being answered has it asked again.
    private async Task<ChannelSession?> AsSharedNowAsync(string topicId, Func<string, Task<ChannelSession?>> ask)
    {
        while (true)
        {
            var audience = streamService.AudienceOf(topicId);
            var session = await ask(topicId);
            if (audience == streamService.AudienceOf(topicId))
            {
                return session;
            }
        }
    }

    private async Task<ChannelSession?> SessionHeldToAsync(string topicId, Action<TopicMetadata?> require)
    {
        if (!sessionService.TryGetSession(topicId, out var session) || session is null)
        {
            return null;
        }

        require(await threadStore.TopicOfAsync(session));
        return session;
    }
}
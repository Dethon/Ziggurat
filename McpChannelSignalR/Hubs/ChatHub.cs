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

// The WebChat hub. Its public methods are the wire API installed pages call by name: never rename or
// re-sign one (chat-hub.md, chat-queue.md).
//   ChatHub.cs              the connection's person, space and the topic-visibility guards
//   ChatHub.Household.cs    the household's agents, spaces and people
//   ChatHub.Attachments.cs  composer limits, file tickets, and the file checks on admission
//   ChatHub.Send.cs         sending a turn, following and resuming its stream
//   ChatHub.Queue.cs        the queue behind a running reply, steering and stop
//   ChatHub.Topics.cs       the topic list and each topic's save, share, archive, read and delete
//   ChatHub.Rewrites.cs     in-place edits of a conversation's line, and forks
//   ChatHub.Approvals.cs    approvals, alerts and push subscriptions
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
    PersonTurns turns,
    QueueNews queueNews,
    IHouseholdConfiguration households,
    ILogger<ChatHub> logger) : Hub
{
    private readonly HouseholdAgentCatalogue _agents = new(households, catalog);

    // Told when the household could not be asked for its person: signed out since, or the accounts
    // service unreachable just now.
    private const string UnvouchedSpacesError = "This household's spaces could not be read right now.";

    private const string UnvouchedAgentsError = "This household's agents could not be read right now.";

    private const string UnvouchedPeopleError = "This household's people could not be read right now.";

    // The person the proxy's session check named as the connection arrived; without it
    // SignedInConnectionFilter admits no call.
    internal const string AccountItem = "Account";

    // The name that account goes by, as the accounts service said on arrival; absent when it could not.
    internal const string DisplayNameItem = "DisplayName";

    // The space joined last, the household's spaces as of that join, and the removed spaces' slugs that
    // space lists beside its own.
    private const string SpaceSlugItem = "SpaceSlug";
    private const string HouseholdSpacesItem = "HouseholdSpaces";
    private const string ListedWithItem = "ListedWith";

    private const string NoSuchConversation = TopicRefusals.NoSuchConversation;

    // Seeing a topic is not writing in it (a sees-all reader changes nothing in another's private one).
    private const string ReadOnlyConversation = "Only the person whose conversation this is can change it until they share it.";

    // Continuing a shared topic is not deciding it: its name and whether it exists stay its owner's.
    private const string OwnersConversation = "Only the person whose conversation this is can rename, archive or delete it.";

    // Another household's space is answered as one that does not exist, so naming it tells nothing.
    private const string NoSuchSpace = "No such space.";

    private string? CurrentSpaceSlug =>
        Context.Items.TryGetValue(SpaceSlugItem, out var slug) ? slug as string : null;

    // Both asked once on JoinSpace, so a page costs no configuration read and no scan.
    private IReadOnlyList<HouseholdSpace>? JoinedHouseholdSpaces =>
        Context.Items.TryGetValue(HouseholdSpacesItem, out var spaces) ? spaces as IReadOnlyList<HouseholdSpace> : null;

    private IReadOnlyList<string> ListedWith(string spaceSlug) =>
        spaceSlug == CurrentSpaceSlug && Context.Items.TryGetValue(ListedWithItem, out var slugs) && slugs is IReadOnlyList<string> listed
            ? listed
            : [];

    // A topic's news is heard in its own space while the household has it, else in the default space
    // that lists it now: nobody can join a removed one.
    private string HeardIn(string topicSlug) =>
        JoinedHouseholdSpaces is { } spaces ? SpaceListing.ShownIn(topicSlug, spaces) : topicSlug;

    private ForwardedAccount SignedIn => (ForwardedAccount)Context.Items[AccountItem]!;

    private TopicViewer Viewer => SignedIn.Viewer;

    // The account's name, or its id when no name was learned.
    private string TurnSender => Context.Items.TryGetValue(DisplayNameItem, out var name) && name is string { Length: > 0 } shown
        ? shown
        : SignedIn.UserId;

    // Captured now, so the turn can be sent and vouched for after this call is over.
    private SenderSnapshot SenderOf(string topicId, ChannelSession session) =>
        SenderSnapshot.Of(SignedIn, TurnSender, topicId, session);

    // Liveness probe on foreground: a backgrounded mobile connection can report Connected over a dead socket.
    public bool Ping() => true;

    // No for another person's private topic, a conversation another topic holds, and one no topic holds
    // that this topic's own id does not name (another channel's, which nobody reads by naming it).
    public async Task<bool> StartSession(string agentId, string topicId, long chatId, long threadId, string? topicName = null)
    {
        var held = await threadStore.GetTopicByChatIdAndThreadIdAsync(agentId, chatId, threadId);
        var mayOpen = held is null
            ? IsItsOwnConversation(topicId, chatId, threadId)
            : held.TopicId == topicId && Viewer.Sees(held);
        return mayOpen && sessionService.StartSession(topicId, agentId, chatId, threadId, CurrentSpaceSlug, topicName);
    }

    // A topic that holds nothing yet can only be over the conversation its own id names, which nobody else has.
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

    // A session no topic holds yet is an unsaved topic whose id only its opener knows; any other is held
    // to its topic's rule (TopicOfAsync).
    private Task<ChannelSession?> SessionToReadAsync(string topicId) => SessionHeldToAsync(topicId, RequireSees);

    private Task<ChannelSession?> SessionToContinueAsync(string topicId) => SessionHeldToAsync(topicId, RequireMayContinue);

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
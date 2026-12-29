using Domain.Conversations;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Helpers;
using WebChat.Client.Models;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Toast;

namespace WebChat.Client.State.Topics;

// Starts a conversation from what it opens with: the person's words, or a file picked before any were
// typed. It is shown, open and empty, only once the hub holds it, and only to a person still where they asked
// for it: a start takes as long as the connection does, and opened over what they went on to it took the voice
// mode turned on there with it.
public sealed class NewConversation(
    IDispatcher dispatcher,
    TopicsStore topicsStore,
    OpenConversation openConversation,
    AgentSettingsStore agentSettingsStore,
    ApprovalWaiverStore approvalWaivers,
    IChatSessionService sessionService,
    ITopicService topicService,
    IApprovalService approvalService,
    IChatLiveConnection liveConnection,
    TimeProvider timeProvider)
{
    private const int Attempts = 6;
    private const int LongestName = 50;

    // asked: what was open when they were sent or the file was picked, whose agent and space it is for.
    public Task<ConversationStart> StartWithWordsAsync(string words, OpenConversation.Place asked) =>
        StartAsync(asked, NamedAfter(words), nameFromFile: false);

    public Task<ConversationStart> StartWithFileAsync(string fileName, OpenConversation.Place asked) =>
        StartAsync(asked, fileName, nameFromFile: true);

    public static string NamedAfter(string words) =>
        words.Length > LongestName ? words[..LongestName] + "..." : words;

    private async Task<ConversationStart> StartAsync(OpenConversation.Place asked, string name, bool nameFromFile)
    {
        // None is picked only while the hub has yet to list them.
        if (asked.AgentId is not { } agentId)
        {
            return new ConversationStart.NotLive();
        }

        // Read once: opening anything else while it starts drops the switch, not what it was begun with.
        var waived = approvalWaivers.State.NextWaived;
        var start = await BeginAsync(Compose(asked.Space, agentId, name, nameFromFile), waived);
        if (start is ConversationStart.Started { Topic: var topic })
        {
            if (waived)
            {
                dispatcher.Dispatch(new WaiveApprovals(null, Waived: false));
            }

            Show(topic, asked);
        }

        return start;
    }

    // The list on screen is its space's alone.
    private void Show(StoredTopic topic, OpenConversation.Place asked)
    {
        var stillThere = openConversation.Shown == asked;
        if (openConversation.Shown.Space == asked.Space)
        {
            dispatcher.Dispatch(new AddTopic(topic));
        }

        if (stillThere)
        {
            dispatcher.Dispatch(new SelectTopic(topic.TopicId, Begun: true));
            TopicListMoves.ToTheStartersOwn(topic, topicsStore.State, dispatcher);
        }

        dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
    }

    private StoredTopic Compose(string space, string agentId, string name, bool nameFromFile)
    {
        var state = topicsStore.State;
        var topicId = ConversationIdGenerator.NewTopicId();
        var identity = ConversationIdGenerator.CreateFor(topicId);
        return new StoredTopic
        {
            TopicId = topicId,
            ChatId = identity.ChatId,
            ThreadId = identity.ThreadId,
            AgentId = agentId,
            Name = name,
            NameIsAStandIn = nameFromFile,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
            SpaceSlug = space,

            // The starter's own, private, as the hub saves it whatever the browser sends: so the
            // list judges its row by whose it is (TopicsState.Lists) before the server says so.
            OwnerId = state.Viewer?.UserId,
            TenantId = state.Viewer?.TenantId,

            // Begun on the last pick; from here on the pick is the conversation's own.
            ConfigPatch = AgentSettingsSelectors.GetConfigPatch(
                agentSettingsStore.State, state.Agents, agentId, topic: null)
        };
    }

    // A renewal (anybody's access changing in the household starts one) cuts a call off without saying whether
    // the hub had it, and a save it had left a conversation the person was told had not gone through: sending
    // again made a second. Starting and saving a topic whose id is chosen here are the same made once or twice
    // (a second save is its owner naming it what it is), so they are made again once the connection is back.
    // More than once: access changes come in bursts, and the renewal after the one waited out cut the second
    // try off as it had the first.
    private async Task<ConversationStart> BeginAsync(StoredTopic topic, bool waived)
    {
        var start = await TryAsync(topic, waived);
        for (var again = 1;
             start is ConversationStart.NotLive && again < Attempts && await liveConnection.EnsureLiveAsync();
             again++)
        {
            start = await TryAsync(topic, waived);
        }

        return start;
    }

    // Started only once saved: no other call makes a new topic the hub's, so one shown over a save a renewal
    // cut off was a row no list would hold again, its turn's words lost with it once the page reloaded.
    private async Task<ConversationStart> TryAsync(StoredTopic topic, bool waived) =>
        await sessionService.StartSessionAsync(topic) switch
        {
            SessionStart.Refused => new ConversationStart.Refused(),
            SessionStart.Started when (await topicService.SaveTopicAsync(topic.ToMetadata(), isNew: true)).IsLive
                                      && (!waived || await WaiveAsync(topic)) =>
                new ConversationStart.Started(topic),
            _ => new ConversationStart.NotLive()
        };

    // Before anything is sent in it, so its first turn already asks nothing. Refused, it is begun all the same and
    // asks, which the person is told.
    private async Task<bool> WaiveAsync(StoredTopic topic)
    {
        try
        {
            if (!(await approvalService.SetApprovalsWaivedAsync(topic.AgentId, topic.ChatId, topic.TopicId, waived: true)).IsLive)
            {
                return false;
            }

            dispatcher.Dispatch(new ApprovalsWaived(topic.TopicId, Waived: true));
        }
        catch (HubException refused)
        {
            dispatcher.Dispatch(new ShowError(HubRefusal.MessageOf(refused)));
        }

        return true;
    }
}

// What came of starting a conversation: the hub holds it and it is on screen, the hub answered no, or it
// could not be asked and the connection did not come back. A refusal the hub words itself is thrown, as
// any hub call's is (HubException).
public abstract record ConversationStart
{
    public sealed record Started(StoredTopic Topic) : ConversationStart;

    public sealed record Refused : ConversationStart;

    public sealed record NotLive : ConversationStart;
}
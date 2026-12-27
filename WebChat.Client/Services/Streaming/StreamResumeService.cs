using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Question;
using WebChat.Client.State.Queue;
using WebChat.Client.State.Topics;

namespace WebChat.Client.Services.Streaming;

public sealed class StreamResumeService(
    IChatMessagingService messagingService,
    ITopicService topicService,
    IApprovalService approvalService,
    IDispatcher dispatcher,
    TopicStreams topicStreams,
    TopicsStore topicsStore,
    MessagesStore messagesStore,
    IPageVisibility pageVisibility,
    ILogger<StreamResumeService> logger) : IStreamResumeService
{
    private readonly ReplySettling _settling = new(dispatcher, topicService, topicsStore, messagesStore, pageVisibility);

    public Task CatchUpWithHistoryAsync(StoredTopic topic) => _settling.LearnEntryIdsAsync(topic);

    public Task TryResumeStreamAsync(StoredTopic topic, bool wasAway = false) =>
        ResumeAsync(topic, topicStreams.TryBeginResume, toldOfAStart: false, wasAway);

    public Task FollowAsync(StoredTopic topic, long? started) =>
        topicStreams.ToldOfAStart(topic.TopicId, started)
            ? Task.CompletedTask
            : ResumeAsync(topic, topicId => topicStreams.TryBeginFollowing(topicId, started), toldOfAStart: true);

    // A hub that could not say where a reply is may a moment later.
    private static readonly TimeSpan[] _askAgainAfter = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)];

    private async Task ResumeAsync(
        StoredTopic topic, Func<string, StreamLease?> claim, bool toldOfAStart, bool wasAway = false, int unsaid = 0)
    {
        // One question, not three. Nothing back means the topic is already resuming or already
        // streaming, and either way this resume has nothing to do.
        // A reply this page was showing when its wire was lost: the page has been away since, for as
        // long as a phone sleeps.
        wasAway |= awaitsItsWire();
        if (claim(topic.TopicId) is not { } lease)
        {
            return;
        }

        // The lease is handed to the stream that takes over the topic. Until that happens it is
        // this method's to release, or a resume that finds nothing would hold the topic forever. One
        // that could not ask says nothing about the reply: a reply it claimed while it waited for its
        // wire goes back to waiting, where ending it would draw a running reply as over.
        var resume = Resume.NothingToFollow;
        var startedSince = false;
        try
        {
            resume = await TakeUpAsync(topic, lease, wasAway);
        }
        catch (HubException refused) when (
            refused.Message.Contains(TopicRefusals.NoSuchConversation, StringComparison.Ordinal)
            && (wasAway || ShowsTheDevicesCopy(topic.TopicId)))
        {
            // Deleted, or no longer this person's to see (made private, a sees-all grant withdrawn), since
            // the page or the device last heard of it: what it shows is not left on screen as if the
            // conversation were still there. It is the hub that says so: the list it answers first is one
            // page, and holds neither every conversation nor this one for certain.
            dispatcher.Dispatch(new TopicRemoved(topic.TopicId));
            dispatcher.Dispatch(new ClearMessages(topic.TopicId));
        }
        catch (HubException failed) when (!failed.Message.Contains(TopicRefusals.NoSuchConversation, StringComparison.Ordinal))
        {
            // Which is no word that the reply is over: one shown as running goes on waiting for its wire.
            logger.LogWarning(failed, "The hub could not say where the reply of topic {TopicId} is", topic.TopicId);
            resume = Resume.Unsaid;
        }
        finally
        {
            if (resume is Resume.NothingToFollow)
            {
                startedSince = lease.Complete();
            }
            else if (resume is Resume.NotLive or Resume.Unsaid)
            {
                lease.LoseWire(topic);
            }
        }

        if (resume is Resume.Unsaid && unsaid < _askAgainAfter.Length && awaitsItsWire())
        {
            await Task.Delay(_askAgainAfter[unsaid]);
            // Unless a push, an opening or a stop saw to it meanwhile.
            if (awaitsItsWire())
            {
                await ResumeAsync(topic, topicStreams.TryBeginResume, toldOfAStart, unsaid: unsaid + 1);
            }

            return;
        }

        // A reply that started while this was asking: the hub's "nothing" may be from before it began, and the
        // word of it was left with this resume, so the asking is this resume's to do again.
        if (startedSince)
        {
            await FollowNextAsync(topic);
            return;
        }

        // A turn over before this page asked about it — a reply in milliseconds — left nothing to follow,
        // and no wire will bring it here. It ended all the same, and is settled as one read to its end is.
        if (resume is Resume.NothingToFollow && toldOfAStart && messagesStore.State.For(topic.TopicId).IsHeld)
        {
            await _settling.SettleAsync(topic);
        }

        bool awaitsItsWire() => topicStreams.Snapshot(topic.TopicId).AwaitsItsWire;
    }

    private Task FollowNextAsync(StoredTopic topic) =>
        ResumeAsync(topic, topicId => topicStreams.TryBeginFollowing(topicId, started: null), toldOfAStart: true);

    private enum Resume
    {
        HandedOver,
        NothingToFollow,
        NotLive,

        // The hub was asked and could not answer.
        Unsaid
    }

    // What the page shows of the conversation is the device's copy from the last visit.
    private bool ShowsTheDevicesCopy(string topicId) => messagesStore.State.For(topicId).IsTheDevicesCopy;

    // wasAway: the page lost its wire, a reply's or the connection. What it shows of the conversation is then
    // as old as that — a half-written message, a reply that ended since, turns it never heard of — and so
    // is the device's copy of one, so the conversation is read again and the reply drawn over that, in one
    // step: drawn over what the page showed, a message cut mid-word kept only what came after the cut, and
    // the conversation drawn before its reply took the running turn off the page in between.
    private async Task<Resume> TakeUpAsync(StoredTopic topic, StreamLease lease, bool wasAway)
    {
        // Asked again after every wait: the copy may be drawn, or replaced by a send's own read, meanwhile.
        bool showsAnOldOne() => wasAway || ShowsTheDevicesCopy(topic.TopicId);

        // Asked together, since each on its own is a round trip before the reply's first words.
        var asksForState = messagingService.GetStreamStateAsync(topic.TopicId);
        var asksForQuestions = AskedAlongsideAsync(() => approvalService.GetPendingQuestionsForTopicAsync(topic.TopicId));
        var asksForApprovals = AskedAlongsideAsync(() => approvalService.GetPendingApprovalsForTopicAsync(topic.TopicId));
        var streamState = await asksForState;

        // A null answer already means something real — there is no stream in progress —
        // so not live has to stay its own case rather than fold into the same return.
        if (!streamState.IsLive)
        {
            return Resume.NotLive;
        }

        // Asked whether or not a reply is in flight here: a question asked while no page had the
        // conversation open has no stream to arrive on, and one answered or ended while this page
        // was away told it nothing. A read that could not be made says nothing either way.
        var pendingQuestions = await asksForQuestions;
        if (pendingQuestions.IsLive)
        {
            dispatcher.Dispatch(new TopicQuestionsReconciled(topic.TopicId, pendingQuestions.Value ?? []));
        }

        var state = streamState.Value;
        var nothingInFlight = state is null || state is { IsProcessing: false, BufferedMessages.Count: 0 };
        if (nothingInFlight && !showsAnOldOne())
        {
            return Resume.NothingToFollow;
        }

        IReadOnlyList<ChatHistoryMessage>? history = null;
        if (showsAnOldOne() || !messagesStore.State.For(topic.TopicId).IsHeld)
        {
            var read = await topicService.GetHistoryAsync(topic.AgentId, topic.ChatId, topic.ThreadId);
            if (!read.IsLive)
            {
                return Resume.NotLive;
            }

            history = read.Value!;
        }

        // The reply ended while the page was away: the conversation as it was kept is what is left of it.
        if (nothingInFlight)
        {
            if (showsAnOldOne())
            {
                dispatcher.Dispatch(MessagesLoaded.Of(topic.TopicId, history!));
            }

            return Resume.NothingToFollow;
        }

        // The server's answer is the whole truth for this conversation, so it both surfaces
        // the prompts this client never saw and takes away those that were answered or timed out
        // while it was disconnected. A read that could not be made says nothing either way.
        var pendingApprovals = await asksForApprovals;
        if (pendingApprovals.IsLive)
        {
            dispatcher.Dispatch(new TopicApprovalsReconciled(topic.TopicId, pendingApprovals.Value ?? []));
        }

        // What waits behind the reply is asked for too, which this page may have been away for. Not awaited: the
        // reply is shown first, and chips that cannot be read stay as they were. The topic on screen is
        // left to the open and the return to live, which ask already, so it is asked once; a topic
        // resumed behind it has nobody else to ask.
        if (topicsStore.State.SelectedTopicId != topic.TopicId)
        {
            CatchUpQueueAsync(topic.TopicId).LogFaults(logger, "queue catch-up");
        }

        // The conversation and the reply are drawn in one step: drawn without the reply in between, every
        // message of the reply was taken off the page and put back. It comes before opening the wire because
        // opening it waits for the reply's next chunk, and the whole point of a resume is that a client joining
        // mid-reply sees the reply now. Refused only to a lease that no longer holds the topic: a stop or a
        // delete ended it meanwhile.
        if (!topicStreams.TryShowResumed(lease, new ReplyResumed(topic.TopicId, state!, history, wasAway)))
        {
            return Resume.NothingToFollow;
        }

        // A wire that cannot be opened leaves the reply shown and waiting for one: what was just drawn
        // stays as messages, and the reply is asked about again when the page is next live.
        // The wire starts with whatever the stream carried after the state just drawn: opening it
        // took round trips, and a page opening a topic mid-reply lost what was written meanwhile.
        var chunks = await messagingService.ResumeStreamAsync(topic.TopicId, StreamSeen.Of(state!));
        if (!chunks.IsLive)
        {
            return Resume.NotLive;
        }

        topicStreams.Read(lease, reading => ReadAsync(topic, chunks.Value!, reading));
        return Resume.HandedOver;
    }

    // Another reply may have started while this one was still being read: it is followed next.
    private async Task ReadAsync(StoredTopic topic, IAsyncEnumerable<ChatStreamMessage> chunks, StreamLease lease)
    {
        if (await new ReplyReader(dispatcher, messagesStore, _settling).ReadAsync(topic, chunks, lease))
        {
            FollowNextAsync(topic).LogFaults(logger, "next reply");
        }
    }

    // Pushes on their way meanwhile are kept or not by revision.
    private async Task CatchUpQueueAsync(string topicId)
    {
        if (await messagingService.GetQueueAsync(topicId) is { IsLive: true, Value: { } queue })
        {
            dispatcher.Dispatch(new QueueChanged(queue));
        }
    }

    // A hub that refuses the read, one older than this page among them, has said nothing about the
    // cards. It must not end the resume either: a reply still running would be drawn as over.
    private static async Task<HubResult<T>> AskedAlongsideAsync<T>(Func<Task<HubResult<T>>> ask)
    {
        try
        {
            return await ask();
        }
        catch (HubException)
        {
            return HubResult<T>.NotLive;
        }
    }
}
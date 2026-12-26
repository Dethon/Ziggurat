using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Question;
using WebChat.Client.State.Queue;
using WebChat.Client.State.Topics;

namespace WebChat.Client.Services.Streaming;

public sealed class StreamResumeService(
    IChatMessagingService messagingService,
    ITopicService topicService,
    IApprovalService approvalService,
    IStreamingService streamingService,
    IDispatcher dispatcher,
    IMessagePipeline pipeline,
    TopicStreams topicStreams,
    TopicsStore topicsStore,
    MessagesStore messagesStore,
    ILogger<StreamResumeService> logger) : IStreamResumeService
{
    public async Task TryResumeStreamAsync(StoredTopic topic, bool toldOfATurn = false, bool wasAway = false)
    {
        // One question, not three. Nothing back means the topic is already resuming or already
        // streaming, and either way this resume has nothing to do.
        // A reply this page was showing when its wire was lost: the page has been away since, for as
        // long as a phone sleeps.
        wasAway |= topicStreams.Snapshot(topic.TopicId).AwaitsItsWire;
        var lease = topicStreams.TryBeginResume(topic.TopicId);
        if (lease is null)
        {
            return;
        }

        // The lease is handed to the stream that takes over the topic. Until that happens it is
        // this method's to release, or a resume that finds nothing would hold the topic forever. One
        // that could not ask says nothing about the reply: a reply it claimed while it waited for its
        // wire goes back to waiting, where ending it would draw a running reply as over.
        var resume = Resume.NothingInFlight;
        var startedMeanwhile = false;
        try
        {
            resume = await ResumeAsync(topic, lease, wasAway);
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
        finally
        {
            if (resume is Resume.NothingInFlight)
            {
                startedMeanwhile = lease.Complete();
            }
            else if (resume is Resume.NotLive)
            {
                lease.LoseWire(topic);
            }
        }

        // A reply reported started while this was asking: the hub's "nothing" may be from before it began,
        // and the report was swallowed for this resume's sake, so the asking is this resume's to do again.
        if (startedMeanwhile)
        {
            await TryResumeStreamAsync(topic, toldOfATurn: true);
            return;
        }

        // A turn over before this page asked about it — a reply in milliseconds — left nothing to follow,
        // and no wire will bring it here.
        if (resume is Resume.NothingInFlight && toldOfATurn && !wasAway && messagesStore.State.For(topic.TopicId).IsHeld)
        {
            await streamingService.CatchUpWithHistoryAsync(topic);
        }
    }

    private enum Resume
    {
        HandedOver,
        NothingInFlight,
        NotLive
    }

    // What the page shows of the conversation is the device's copy from the last visit.
    private bool ShowsTheDevicesCopy(string topicId) => messagesStore.State.For(topicId).IsTheDevicesCopy;

    // wasAway: the page lost its wire, a reply's or the connection. What it shows of the conversation is then
    // as old as that — a half-written message, a reply that ended since, turns it never heard of — and so
    // is the device's copy of one, so the conversation is read again and the reply drawn over that, in one
    // step: drawn over what the page showed, a message cut mid-word kept only what came after the cut, and
    // the conversation drawn before its reply took the running turn off the page in between.
    private async Task<Resume> ResumeAsync(StoredTopic topic, StreamLease lease, bool wasAway)
    {
        // Asked again after every wait: the copy may be drawn, or replaced by a send's own read, meanwhile.
        bool showsAnOldOne() => wasAway || ShowsTheDevicesCopy(topic.TopicId);

        var streamState = await messagingService.GetStreamStateAsync(topic.TopicId);

        // A null answer already means something real — there is no stream in progress —
        // so not live has to stay its own case rather than fold into the same return.
        if (!streamState.IsLive)
        {
            return Resume.NotLive;
        }

        // Asked whether or not a reply is in flight here: a question asked while no page had the
        // conversation open has no stream to arrive on, and one answered or ended while this page
        // was away told it nothing. A read that could not be made says nothing either way.
        var pendingQuestions = await PendingQuestionsAsync(topic.TopicId);
        if (pendingQuestions.IsLive)
        {
            dispatcher.Dispatch(new TopicQuestionsReconciled(topic.TopicId, pendingQuestions.Value ?? []));
        }

        var state = streamState.Value;
        var nothingInFlight = state is null || state is { IsProcessing: false, BufferedMessages.Count: 0 };
        if (nothingInFlight && !showsAnOldOne())
        {
            return Resume.NothingInFlight;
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

            return Resume.NothingInFlight;
        }

        // The server's answer is the whole truth for this conversation, so it both surfaces
        // a prompt this client never saw and takes away one that was answered or timed out
        // while it was disconnected. A read that could not be made says nothing either way.
        var pendingApproval = await approvalService.GetPendingApprovalForTopicAsync(topic.TopicId);
        if (pendingApproval.IsLive)
        {
            dispatcher.Dispatch(new TopicApprovalsReconciled(topic.TopicId, pendingApproval.Value));
        }

        // An old one is replaced by the conversation and its running reply in one step, below: drawn
        // without the reply in between, every bubble of the reply was taken off the page and put back.
        // Nothing from here on waits, so what the page shows now is what is drawn over.
        var replacesAnOldOne = history is not null && showsAnOldOne();
        if (history is not null && !replacesAnOldOne)
        {
            dispatcher.Dispatch(MessagesLoaded.Of(topic.TopicId, history));
        }

        // So is what waits behind the reply, which this page may have been away for. Not awaited: the
        // reply is shown first, and chips that cannot be read stay as they were. The topic on screen is
        // left to the open and the return to live, which ask already, so it is asked once; a topic
        // resumed behind it has nobody else to ask.
        if (topicsStore.State.SelectedTopicId != topic.TopicId)
        {
            CatchUpQueueAsync(topic.TopicId).LogFaults(logger, "queue catch-up");
        }

        // Single rebuild: buffer + history → merged result
        var existingHistory = replacesAnOldOne
            ? history!.Select(kept => kept.ToChatMessageModel()).ToList()
            : messagesStore.State.For(topic.TopicId).Messages;
        var result = BufferRebuildUtility.ResumeFromBuffer(
            state!.BufferedMessages, existingHistory, state.CurrentPrompt, state.CurrentSenderId);

        // Upgrade the resume to a stream before replaying the buffer into it: the upgrade is
        // what creates the live buffer the replay fills. It comes before opening the wire
        // because opening it waits for the reply's next chunk, and the whole point of a resume
        // is that a client joining mid-reply sees the reply now.
        // Refused only to a lease that no longer holds the topic, which has nothing left to release.
        // The message the reply is writing stays a message of the page's where an old one is replaced: it
        // was one since the wire was lost or the copy was drawn, and moved to the live buffer it would
        // leave the page until the buffer is next sampled.
        // So does one the history already holds, read after the state: it ended in between.
        var kept = result.MergedMessages.LastOrDefault(m => m.IsKept && m.MessageId == state.CurrentMessageId);
        var writing = kept ?? result.StreamingMessage with { MessageId = state.CurrentMessageId };
        var keepsItsMessage = kept is null && replacesAnOldOne && writing is { HasContent: true, MessageId: not null };
        if (!streamingService.TryShowResumedStream(
                lease, writing, state.CurrentMessageId, drawn: keepsItsMessage || kept is not null))
        {
            return Resume.HandedOver;
        }

        if (keepsItsMessage)
        {
            dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, [.. result.MergedMessages, writing]));
        }
        else
        {
            pipeline.ResumeFromBuffer(result, topic.TopicId);
        }

        // A wire that cannot be opened leaves the reply shown and waiting for one: what was just drawn
        // stays as messages, and the reply is asked about again when the page is next live.
        // The wire starts with whatever the stream carried after the state just drawn: opening it
        // took round trips, and a page opening a topic mid-reply lost what was written meanwhile.
        return await streamingService.TryReadResumedStreamAsync(lease, topic, StreamSeen.Of(state!.BufferedMessages))
            ? Resume.HandedOver
            : Resume.NotLive;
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
    private async Task<HubResult<IReadOnlyList<QuestionAskedMessage>>> PendingQuestionsAsync(string topicId)
    {
        try
        {
            return await approvalService.GetPendingQuestionsForTopicAsync(topicId);
        }
        catch (HubException)
        {
            return HubResult<IReadOnlyList<QuestionAskedMessage>>.NotLive;
        }
    }
}
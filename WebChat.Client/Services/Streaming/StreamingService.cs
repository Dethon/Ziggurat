using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace WebChat.Client.Services.Streaming;

public sealed class StreamingService(
    IChatMessagingService messagingService,
    IDispatcher dispatcher,
    ITopicService topicService,
    TopicsStore topicsStore,
    MessagesStore messagesStore,
    AgentSettingsStore agentSettingsStore,
    ComposerStore composerStore,
    TopicStreams topicStreams,
    IMessagePipeline pipeline,
    IPageVisibility pageVisibility) : IStreamingService
{
    // Serialises deciding whether to open a stream and opening it. TopicStreams answers who
    // holds a topic, but that answer is only atomic on its own; the send has a round trip
    // between asking and acting.
    private readonly SemaphoreSlim _streamLock = new(1, 1);

    private readonly ReplyReader _reader = new(
        dispatcher, messagesStore, pipeline,
        new ReplyErrors(dispatcher, messagesStore),
        new ReplySettling(dispatcher, topicService, topicsStore, messagesStore, pageVisibility));

    public Task SendMessageAsync(
        StoredTopic topic,
        string message,
        string? correlationId = null,
        IReadOnlyList<AttachmentReference>? attachments = null) =>
        SendAsync(Compose(topic, message, correlationId, attachments));

    // With no files, and the composer's left where they are.
    public Task SendSpokenAsync(StoredTopic topic, string message, string? correlationId) =>
        SendAsync(Compose(topic, message, correlationId, []) with { Spoken = true });

    private async Task SendAsync(Outgoing outgoing)
    {
        var topic = outgoing.Topic;
        await _streamLock.WaitAsync();
        try
        {
            // Read once, and carried into the send: the round trip below is long enough for a
            // resume to claim the topic, and what may be ended afterwards is the stream this
            // decision was made about, never whatever holds the topic by then.
            var seen = topicStreams.Snapshot(topic.TopicId);
            if (!seen.HasStream)
            {
                await StartNewStreamAsync(outgoing, seen);
                return;
            }

            await EnqueueOrStartAsync(outgoing, seen);
        }
        finally
        {
            _streamLock.Release();
        }
    }

    // A message sent while the topic's reply streams waits in the hub's queue and is drawn by nobody
    // now, so the reply keeps its one bubble: the hub writes it on the stream as its turn starts, and
    // this page draws it there. Decided under the lock, against the stream as it is then: finding none
    // after all, it is sent and drawn as any message is.
    public async Task QueueMessageAsync(
        StoredTopic topic,
        string message,
        string? senderId,
        IReadOnlyList<AttachmentReference>? attachments = null)
    {
        await _streamLock.WaitAsync();
        try
        {
            var outgoing = Compose(topic, message, correlationId: null, attachments);

            var seen = topicStreams.Snapshot(topic.TopicId);
            if (seen.HasStream)
            {
                var queued = await EnqueueAsync(outgoing with { CorrelationId = pipeline.QueueUserMessage() });
                if (queued is null)
                {
                    // Nothing was drawn for it, so its words go back where they were typed; its
                    // files never left the composer.
                    dispatcher.Dispatch(new OfferComposerText(message));
                    return;
                }

                if (queued.Value)
                {
                    ClearSent(outgoing);
                    return;
                }
            }

            // Nothing to queue behind: the reply this page showed is over, and is closed off before
            // the message is drawn under it.
            topicStreams.FinalizeCurrent(topic.TopicId);
            var correlationId = pipeline.SubmitUserMessage(
                topic.TopicId, message, senderId, outgoing.Attachments is { Count: > 0 } references ? references : null);
            await StartNewStreamAsync(outgoing with { CorrelationId = correlationId }, seen);
        }
        finally
        {
            _streamLock.Release();
        }
    }

    // True when the hub queued it, false when nothing was running to queue behind, and null when the
    // person has been told why it went nowhere: not live, or the hub's refusal.
    private async Task<bool?> EnqueueAsync(Outgoing outgoing)
    {
        HubResult<bool> enqueued;
        try
        {
            enqueued = await messagingService.EnqueueMessageAsync(
                outgoing.Topic.TopicId, outgoing.Message, outgoing.CorrelationId,
                outgoing.ConfigPatch, outgoing.Attachments);
        }
        catch (HubException refused)
        {
            dispatcher.Dispatch(new ShowError(Helpers.HubRefusal.MessageOf(refused)));
            return null;
        }

        if (!enqueued.IsLive)
        {
            dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            return null;
        }

        return enqueued.Value;
    }

    public async Task RerunAsync(
        StoredTopic topic,
        string message,
        string rerunOf,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference> attachments)
    {
        await _streamLock.WaitAsync();
        try
        {
            // The hub refuses to rewrite a topic a reply is running on, so there is nothing to enqueue
            // a reroll behind.
            var seen = topicStreams.Snapshot(topic.TopicId);
            if (seen.HasStream)
            {
                return;
            }

            await StartNewStreamAsync(
                new Outgoing(topic, message, null, configPatch ?? GetConfigPatch(topic), attachments, [], rerunOf), seen);
        }
        finally
        {
            _streamLock.Release();
        }
    }

    public async Task ContinueAsync(StoredTopic topic)
    {
        await _streamLock.WaitAsync();
        try
        {
            var seen = topicStreams.Snapshot(topic.TopicId);
            if (seen.HasStream)
            {
                return;
            }

            await StartNewStreamAsync(
                new Outgoing(topic, "", null, GetConfigPatch(topic), null, [], Continuation: true), seen);
        }
        finally
        {
            _streamLock.Release();
        }
    }

    // One message on its way out: what to say, where it goes, and the composer entries the send
    // empties when it lands. Six arguments travelled together through four methods before this.
    // RerunOf: the message the conversation ends on, answered again (a reroll).
    private sealed record Outgoing(
        StoredTopic Topic,
        string Message,
        string? CorrelationId,
        AgentConfigPatch? ConfigPatch,
        IReadOnlyList<AttachmentReference>? Attachments,
        IReadOnlyList<ComposerAttachment> Sending,
        string? RerunOf = null,
        bool Continuation = false,
        bool Spoken = false);

    private async Task EnqueueOrStartAsync(Outgoing outgoing, TopicStreamSnapshot seen)
    {
        // A not-live enqueue is not the server saying "there is no stream to enqueue onto".
        // Falling through here would open a second stream over a transport that cannot carry it
        // and show the user a reply that has already failed.
        if (await EnqueueAsync(outgoing) is not { } enqueued)
        {
            return;
        }

        if (!enqueued)
        {
            await StartNewStreamAsync(outgoing, seen);
            return;
        }

        ClearSent(outgoing);
    }

    // Read before the send and cleared after it, so an attachment cannot ride a second message. A retry
    // brings its own references and leaves the composer alone; everything else sends what the composer
    // holds and empties exactly that.
    private Outgoing Compose(
        StoredTopic topic, string message, string? correlationId, IReadOnlyList<AttachmentReference>? attachments)
    {
        IReadOnlyList<ComposerAttachment> sending = attachments is null
            ? ComposerSelectors.Ready(composerStore.State.For(topic.TopicId))
            : [];
        return new Outgoing(
            topic, message, correlationId, GetConfigPatch(topic),
            attachments ?? ComposerSelectors.References(sending),
            sending);
    }

    // The topic as this page holds it now: the caller's copy may predate a pick.
    private AgentConfigPatch? GetConfigPatch(StoredTopic topic) =>
        AgentSettingsSelectors.GetConfigPatch(
            agentSettingsStore.State, topicsStore.State.Agents, topic.AgentId,
            topicsStore.State.Find(topic.TopicId) ?? topic);

    // By local id, so a file picked during the send's round trip stays in the composer instead of
    // being swept away with the ones that travelled.
    private void ClearSent(Outgoing sent)
    {
        if (sent.Sending.Count > 0)
        {
            dispatcher.Dispatch(new ClearAttachments(sent.Topic.TopicId, sent.Sending.Select(a => a.LocalId).ToList()));
        }
    }

    // The lease already holds the topic, so there is nothing left to decide here and no lock to
    // take: the resume that was granted it is the only one that can get this far.
    public bool TryShowResumedStream(
        StreamLease lease, ChatMessageModel streamingMessage, string? startMessageId, bool drawn = false) =>
        topicStreams.TryShowResumed(lease, streamingMessage, startMessageId, drawn);

    // Opening the stream is what waits for the reply's next chunk, so it happens after the
    // reply is already showing. Recovery the user never asked for: nothing is said when it
    // cannot be opened — the caller ends the stream, which keeps what was shown as a message.
    public async Task<bool> TryReadResumedStreamAsync(StreamLease lease, StoredTopic topic, StreamSeen? seen = null)
    {
        var chunks = await messagingService.ResumeStreamAsync(topic.TopicId, seen);
        if (!chunks.IsLive)
        {
            return false;
        }

        topicStreams.Read(lease, running => _reader.ReadAsync(topic, chunks.Value!, running));
        return true;
    }

    private async Task StartNewStreamAsync(Outgoing outgoing, TopicStreamSnapshot seen)
    {
        var topic = outgoing.Topic;
        var chunks = await OpenSendStreamAsync(outgoing);

        // Open only a stream that has actually started. The old order announced first and
        // discovered afterwards, which is how a user was shown a reply that never spoke.
        if (chunks is null)
        {
            return;
        }

        ClearSent(outgoing);

        // Reached either on an idle topic, where there was nothing to end, or after the server
        // said there was nothing to enqueue onto — which means the reply we saw is over. Ending
        // that one keeps what it wrote and frees the topic for this one.
        topicStreams.EndIfUnchanged(topic.TopicId, seen);

        // Nothing back means a resume claimed the topic while this send was waiting, so the
        // reply is already being read. Both readers are on the topic's one stream server side,
        // so the one holding the topic delivers what this send asked for too — every chunk of a
        // turn, as long as its wire opened before the turn ended. Not what the hub answers instead
        // of a turn: a refusal completes the topic's stream before the resume's wire is open, and
        // "Session not found" is never on it, so this wire is still read for that — and for a reply
        // over before the resume's wire opened, which that wire then never carries. A new
        // conversation's first message is this race every time, since selecting the topic starts a
        // resume, and the hub's OnStreamStarted for this very send starts another.
        var opened = topicStreams.TryOpen(
            topic.TopicId,
            new ChatMessageModel { Role = "assistant" },
            currentMessageId: null,
            lease => _reader.ReadAsync(topic, chunks, lease, refusal => GiveBack(outgoing, refusal)));
        if (opened is null)
        {
            _ = ShowWhatTheHolderMissesAsync(topic, chunks, outgoing, topicStreams.Snapshot(topic.TopicId).Completion);
        }
    }

    // The losing wire's errors at once, and its reply only if the holder never showed it: the two wires
    // share no numbering to merge chunks by, so the holder's is the reply as long as it read the turn. An
    // error on it is this send's — the hub refusing it as it queued it behind another member's running
    // reply — so it is drawn under the send's own message, never at the end, where it would sit between
    // that member's message and the reply to it.
    private async Task ShowWhatTheHolderMissesAsync(
        StoredTopic topic, IAsyncEnumerable<ChatStreamMessage> chunks, Outgoing sent, Task? holderEnded)
    {
        var said = new List<ChatStreamMessage>();
        dispatcher.Dispatch(new SendReadsItsOwnWire(topic.TopicId));
        try
        {
            await foreach (var chunk in chunks)
            {
                if (chunk.RefusedSend && chunk.Error is { } refusal)
                {
                    GiveBack(sent, refusal);
                }
                else if (chunk.Error is { } error && !TransientErrorFilter.IsTransientErrorMessage(error))
                {
                    _reader.Errors.ShowUnder(topic.TopicId, sent.CorrelationId, error);
                }
                else if (chunk is { UserMessage: null, ApprovalRequest: null, Question: null, MessageId: not null }
                         && (!string.IsNullOrEmpty(chunk.Content) || !string.IsNullOrEmpty(chunk.Reasoning)
                             || chunk.Tools is { Count: > 0 }))
                {
                    said.Add(chunk);
                }
            }
        }
        catch
        {
            // The holder's wire answers for the reply; a drop on this one says nothing new.
            dispatcher.Dispatch(new ReplyReadOffTheSendsWire(topic.TopicId, []));
            return;
        }

        dispatcher.Dispatch(new ReplyReadOffTheSendsWire(
            topic.TopicId,
            [
                .. said.GroupBy(chunk => chunk.MessageId!).Select(message =>
                    message.Aggregate(new ChatMessageModel { Role = "assistant" }, BufferRebuildUtility.AccumulateChunk))
            ]));
        if (said.Count == 0 || holderEnded is null)
        {
            return;
        }

        await holderEnded;
        if (ShowMissedReply(topic.TopicId, said))
        {
            // The holder named what it drew as it ended, before this was drawn.
            await _reader.Settling.LearnEntryIdsAsync(topic);
        }
    }

    // What the holder never drew of this wire's reply, message by message: a message it showed is
    // finalized under its id, and one still streaming under a newer holder is that holder's to show.
    private bool ShowMissedReply(string topicId, IReadOnlyList<ChatStreamMessage> said)
    {
        if (topicsStore.State.Topics.All(t => t.TopicId != topicId)
            || messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId) is null)
        {
            return false;
        }

        var current = topicStreams.Snapshot(topicId).CurrentMessageId;
        var missed = said.GroupBy(chunk => chunk.MessageId!)
            .Where(message => message.Key != current && !messagesStore.State.IsFinalized(topicId, message.Key))
            .ToList();
        missed.ForEach(message => dispatcher.Dispatch(new AddMessage(
            topicId,
            message.Aggregate(new ChatMessageModel { Role = "assistant" }, BufferRebuildUtility.AccumulateChunk),
            message.Key)));
        return missed.Count > 0;
    }

    // A send the hub refused as it queued it was never taken: drawn as sent before the page knew a reply
    // ran, it is taken off again, the refusal told, and its words and files go back to the composer, as
    // for one EnqueueMessage refused.
    private void GiveBack(Outgoing sent, string refusal)
    {
        var topicId = sent.Topic.TopicId;
        dispatcher.Dispatch(new ShowError(refusal));
        if (sent.CorrelationId is { } drawn)
        {
            dispatcher.Dispatch(new TakeOffSentMessages(topicId, [drawn]));
        }

        dispatcher.Dispatch(new ReturnToComposer(topicId,
            [new ReturnedMessage(sent.CorrelationId ?? "", sent.Message, sent.Attachments ?? [], null, sent.CorrelationId)]));
    }

    // Null means the send could not be made and the user has been told. The send is theirs, so
    // this is the one stream verb that raises a toast.
    private async Task<IAsyncEnumerable<ChatStreamMessage>?> OpenSendStreamAsync(Outgoing outgoing)
    {
        var chunks = outgoing.Continuation
            ? await messagingService.SendContinueAsync(outgoing.Topic.TopicId, outgoing.CorrelationId, outgoing.ConfigPatch)
            : outgoing.Spoken
            ? await messagingService.SendSpokenAsync(
                outgoing.Topic.TopicId, outgoing.Message, outgoing.CorrelationId, outgoing.ConfigPatch)
            : outgoing.RerunOf is { } rerunOf
            ? await messagingService.SendRerunAsync(
                outgoing.Topic.TopicId, outgoing.Message, outgoing.CorrelationId,
                outgoing.ConfigPatch, outgoing.Attachments, rerunOf)
            : await messagingService.SendMessageAsync(
                outgoing.Topic.TopicId, outgoing.Message, outgoing.CorrelationId,
                outgoing.ConfigPatch, outgoing.Attachments);
        if (chunks.IsLive)
        {
            return chunks.Value!;
        }

        dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
        return null;
    }

    public Task CatchUpWithHistoryAsync(StoredTopic topic) => _reader.Settling.LearnEntryIdsAsync(topic);
}
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace WebChat.Client.State.Effects;

public sealed class SendMessageEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly IChatSessionService _sessionService;
    private readonly IStreamingService _streamingService;
    private readonly TopicStreams _topicStreams;
    private readonly ITopicService _topicService;
    private readonly IChatMessagingService _messagingService;
    private readonly IChatLiveConnection _liveConnection;
    private readonly ConnectionStore _connectionStore;
    private readonly TimeProvider _timeProvider;
    private readonly UserIdentityStore _userIdentityStore;
    private readonly IMessagePipeline _pipeline;
    private readonly ComposerStore _composerStore;
    private readonly SpaceStore _spaceStore;
    private readonly AgentSettingsStore _agentSettingsStore;
    private readonly ILogger<SendMessageEffect> _logger;
    private readonly IDisposable _sendMessageRegistration;
    private readonly IDisposable _cancelStreamingRegistration;
    private readonly IDisposable _retryLastMessageRegistration;
    private readonly IDisposable _retryRefusedRegistration;
    private readonly IDisposable _sendRerunRegistration;
    private readonly IDisposable _continueRegistration;

    public SendMessageEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        MessagesStore messagesStore,
        IChatSessionService sessionService,
        IStreamingService streamingService,
        TopicStreams topicStreams,
        ITopicService topicService,
        IChatMessagingService messagingService,
        IChatLiveConnection liveConnection,
        ConnectionStore connectionStore,
        UserIdentityStore userIdentityStore,
        IMessagePipeline pipeline,
        ComposerStore composerStore,
        SpaceStore spaceStore,
        AgentSettingsStore agentSettingsStore,
        TimeProvider timeProvider,
        ILogger<SendMessageEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _messagesStore = messagesStore;
        _sessionService = sessionService;
        _streamingService = streamingService;
        _topicStreams = topicStreams;
        _topicService = topicService;
        _messagingService = messagingService;
        _liveConnection = liveConnection;
        _connectionStore = connectionStore;
        _timeProvider = timeProvider;
        _userIdentityStore = userIdentityStore;
        _pipeline = pipeline;
        _composerStore = composerStore;
        _spaceStore = spaceStore;
        _agentSettingsStore = agentSettingsStore;
        _logger = logger;

        _sendMessageRegistration = dispatcher.RegisterHandler<SendMessage>(action =>
            HandleSendMessageAsync(action).LogFaults(_logger, nameof(SendMessage)));
        _cancelStreamingRegistration = dispatcher.RegisterHandler<CancelStreaming>(action =>
            HandleCancelStreamingAsync(action.TopicId).LogFaults(_logger, nameof(CancelStreaming)));
        _retryLastMessageRegistration = dispatcher.RegisterHandler<RetryLastMessage>(action =>
            HandleRetryLastMessageAsync(action).LogFaults(_logger, nameof(RetryLastMessage)));

        // Not taken back first, as the last message is: turns followed it, and the conversation keeps a
        // failed turn where it was once another follows, so the message goes again where a new one goes.
        _retryRefusedRegistration = dispatcher.RegisterHandler<RetryRefused>(action =>
            dispatcher.Dispatch(new SendMessage(action.TopicId, action.Refused.Content, action.Refused.Attachments ?? [])));
        _sendRerunRegistration = dispatcher.RegisterHandler<SendRerun>(action =>
            HandleSendRerunAsync(action).LogFaults(_logger, nameof(SendRerun)));
        _continueRegistration = dispatcher.RegisterHandler<ContinueReply>(action =>
            HandleContinueAsync(action.TopicId).LogFaults(_logger, nameof(ContinueReply)));
    }

    private async Task HandleCancelStreamingAsync(string topicId)
    {
        var cancelled = await _messagingService.CancelTopicAsync(topicId);

        // Marking the reply stopped when the stop never reached the server would surprise the
        // user the moment it carries on.
        if (!cancelled.IsLive)
        {
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            return;
        }

        // The server closes the stream when it is asked to cancel a topic, so the chunk loop
        // ends by itself. Ending the lease here keeps the text that already arrived and takes
        // the topic out of streaming at once; the drained loop's own ending changes nothing.
        _topicStreams.End(topicId);
    }

    private async Task HandleSendMessageAsync(SendMessage action)
    {
        if (!await WaitOutAnInterruptionAsync(action))
        {
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            GiveBack(action);
            return;
        }

        try
        {
            await SendAsync(action);
        }
        catch
        {
            // The message is already rendered locally, so a fault here means it never reached
            // the server. Same feedback as the not-live branches; the rethrow is what LogFaults
            // observes.
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            throw;
        }
    }

    // How long a send waits for a connection that is not live before its words go back to the
    // composer. Most interruptions are a rebuild of a couple of seconds, which the person then never
    // hears of; one that outlasts this is worth telling, and words sent much later than they were
    // written are not what was asked.
    public static readonly TimeSpan HoldFor = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan HoldRetryDelay = TimeSpan.FromMilliseconds(500);

    // False when the connection did not come back in time. Only a send made while the page already
    // knows it is not live waits: on a live one this costs nothing, not even the probe.
    private async Task<bool> WaitOutAnInterruptionAsync(SendMessage action)
    {
        if (_connectionStore.State.Status == ConnectionStatus.Connected)
        {
            return true;
        }

        _dispatcher.Dispatch(new SendHeld(action.Message));
        try
        {
            var deadline = _timeProvider.GetUtcNow() + HoldFor;
            while (!await _liveConnection.EnsureLiveAsync())
            {
                if (_timeProvider.GetUtcNow() >= deadline)
                {
                    return false;
                }

                await Task.Delay(HoldRetryDelay, _timeProvider);
            }

            return true;
        }
        finally
        {
            _dispatcher.Dispatch(new SendHoldEnded());
        }
    }

    private async Task SendAsync(SendMessage action)
    {
        var state = _topicsStore.State;
        StoredTopic topic;

        // Read before the send, which is what clears the composer: the bubble the person sees
        // has to carry what they attached. A retry brings its own, because the message it is
        // re-sending emptied the composer when it first went out.
        var attached = action.Attachments
            ?? ComposerSelectors.References(
                ComposerSelectors.Ready(_composerStore.State.For(action.TopicId)))
            ?? [];

        if (string.IsNullOrEmpty(action.TopicId))
        {
            var topicName = TopicName(action.Message, attached);
            var topicId = ConversationIdGenerator.NewTopicId();
            var identity = ConversationIdGenerator.CreateFor(topicId);
            topic = new StoredTopic
            {
                TopicId = topicId,
                ChatId = identity.ChatId,
                ThreadId = identity.ThreadId,
                AgentId = state.SelectedAgentId!,
                Name = topicName,
                CreatedAt = DateTime.UtcNow,
                SpaceSlug = _spaceStore.State.CurrentSlug,

                // The starter's own, private, as the hub saves it whatever the browser sends: so the
                // list judges its row by whose it is (TopicsState.Lists) before the server says so.
                OwnerId = state.Viewer?.UserId,
                TenantId = state.Viewer?.TenantId,

                // Begun on the last pick; from here on the pick is the conversation's own.
                ConfigPatch = AgentSettingsSelectors.GetConfigPatch(
                    _agentSettingsStore.State, state.Agents, state.SelectedAgentId!, topic: null)
            };

            // A renewal (anybody's access changing in the household starts one) cuts a call off without
            // saying whether the hub had it, and a save it had left a conversation the person was told had
            // not gone through: sending again made a second. Starting and saving a topic whose id is chosen
            // here are the same made once or twice (a second save is its owner naming it what it is), so
            // they are made again once the connection is back; only one that does not come back gives up.
            // More than once: access changes come in bursts, and the renewal after the one waited out cut the
            // second try off as it had the first.
            var begun = await BeginAsync(topic);
            for (var again = 1; begun is null && again < BeginAttempts && await _liveConnection.EnsureLiveAsync(); again++)
            {
                begun = await BeginAsync(topic);
            }

            // Three outcomes, not two. A server that refuses is live and has answered, and
            // stays as silent as it is today; a call that could not be made says so once.
            if (begun is null)
            {
                _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
                GiveBack(action);
                return;
            }

            if (begun is false)
            {
                return;
            }

            _dispatcher.Dispatch(new AddTopic(topic));
            _dispatcher.Dispatch(new SelectTopic(topic.TopicId));
            _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, []));
            TopicListMoves.ToTheStartersOwn(topic, _topicsStore.State, _dispatcher);
        }
        else
        {
            topic = state.Find(action.TopicId)
                    ?? throw new InvalidOperationException($"No topic {action.TopicId} to send in.");
            RenameFromOpeningText(topic, action.Message, attached);

            if (_sessionService.CurrentTopic?.TopicId != topic.TopicId)
            {
                var started = await _sessionService.StartSessionAsync(topic);
                if (!started.IsLive)
                {
                    _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
                    GiveBack(action);
                    return;
                }
            }

            // The app opens on the device's copy of the last conversation, and the person may type at
            // once. What they send goes onto the conversation as the hub has it: sent onto the copy,
            // the copy could not be replaced after without taking the message off the page.
            if (_messagesStore.State.RestoredTopics.Contains(topic.TopicId))
            {
                var history = await _topicService.GetHistoryAsync(topic.AgentId, topic.ChatId, topic.ThreadId);
                if (!history.IsLive)
                {
                    _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
                    GiveBack(action);
                    return;
                }

                if (_messagesStore.State.RestoredTopics.Contains(topic.TopicId))
                {
                    _pipeline.LoadHistory(topic.TopicId, history.Value!);
                }
            }
        }

        var senderId = _userIdentityStore.State.SignedIn?.UserId;

        // Sent while the reply streams, it waits its turn in the hub's queue and is drawn once that
        // turn starts; drawing it now would cut the reply in two.
        if (_topicStreams.Snapshot(topic.TopicId).HasStream)
        {
            await _streamingService.QueueMessageAsync(topic, action.Message, senderId, action.Attachments);
            return;
        }

        // Close off the bubble the agent is writing before the user's own message goes in.
        // Nothing to close on a topic with no reply in flight.
        _topicStreams.FinalizeCurrent(topic.TopicId);

        // Submit user message through pipeline (handles correlation tracking and AddMessage dispatch)
        var correlationId = _pipeline.SubmitUserMessage(
            topic.TopicId, action.Message, senderId,
            attached.Count == 0 ? null : attached);

        // Delegate to streaming service (handles stream reuse internally). Awaited so a fault
        // opening the send lands in the catch above; the call returns once the stream is open,
        // not when the reply completes.
        await (action.Spoken
            ? _streamingService.SendSpokenAsync(topic, action.Message, correlationId)
            : _streamingService.SendMessageAsync(topic, action.Message, correlationId, action.Attachments));
    }

    // Whether the hub has the new topic: true once started and saved, false if it refused to start it, null
    // if a call could not be made. Saved before it is shown: no other call makes a new topic the hub's, so
    // one shown over a save a renewal cut off was a row no list would hold again, its turn's words lost with
    // it once the page reloaded.
    private const int BeginAttempts = 6;

    private async Task<bool?> BeginAsync(StoredTopic topic)
    {
        var started = await _sessionService.StartSessionAsync(topic);
        if (!started.IsLive)
        {
            return null;
        }

        if (!started.Value)
        {
            return false;
        }

        return (await _topicService.SaveTopicAsync(topic.ToMetadata(), isNew: true)).IsLive ? true : null;
    }

    // The send took the words out of the composer, and a session that could not be started sent them
    // nowhere: they go back where they were typed, files and all, as a stop's returned messages do (a
    // renewal of the connection, which anybody's access changing in the household starts, lost them).
    private void GiveBack(SendMessage action) =>
        _dispatcher.Dispatch(new ReturnToComposer(action.TopicId ?? "",
            [new ReturnedMessage(Guid.NewGuid().ToString("N"), action.Message, action.Attachments ?? [], null)]));

    // Picking a file with nothing selected starts the conversation there and then, before a word
    // has been typed, so it is named after the file. The opening message is what the person meant
    // to call it, and it renames the conversation the way the header field does — the file's name
    // stands only when the message is nothing but files.
    //
    // Bounded to the opening turn by two conditions, not one: the marker is gone the moment the
    // rename lands, and an empty transcript keeps a send that races a history load from renaming
    // a conversation already under way.
    private void RenameFromOpeningText(
        StoredTopic topic, string message, IReadOnlyList<AttachmentReference> attached)
    {
        var opening = _messagesStore.State.MessagesByTopic.GetValueOrDefault(topic.TopicId, []).Count == 0;

        if (topic.NameFromFile && opening && !string.IsNullOrWhiteSpace(message))
        {
            _dispatcher.Dispatch(new RenameTopic(topic.TopicId, TopicName(message, attached)));
        }
    }

    // A message with attachments and no text is a normal thing to send, so the conversation is
    // named after the first file rather than after nothing.
    private static string TopicName(string message, IReadOnlyList<AttachmentReference> attached)
    {
        var source = string.IsNullOrWhiteSpace(message)
            ? attached.FirstOrDefault()?.FileName ?? TopicsState.NewConversationName
            : message;
        return source.Length > 50 ? source[..50] + "..." : source;
    }

    // The message is shown already: nothing is drawn for it, and the reply streams in under it.
    private async Task HandleSendRerunAsync(SendRerun action)
    {
        if (_topicsStore.State.Find(action.TopicId) is not { } topic)
        {
            return;
        }

        if (_sessionService.CurrentTopic?.TopicId != topic.TopicId
            && !(await _sessionService.StartSessionAsync(topic)).IsLive)
        {
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            return;
        }

        await _streamingService.RerunAsync(topic, action.Message, action.RerunOf, action.ConfigPatch, action.Attachments);
    }

    // Continue's ask is hidden, so nothing is drawn for it: the reply streams on under the one it carries on.
    private async Task HandleContinueAsync(string topicId)
    {
        if (_topicsStore.State.Find(topicId) is not { } topic)
        {
            return;
        }

        if (_sessionService.CurrentTopic?.TopicId != topic.TopicId
            && !(await _sessionService.StartSessionAsync(topic)).IsLive)
        {
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            return;
        }

        await _streamingService.ContinueAsync(topic);
    }

    private async Task HandleRetryLastMessageAsync(RetryLastMessage action)
    {
        // Retried before the page read the history again: the words the failed turn drew may be kept, cut
        // off, or not kept at all, which decides between carrying it on and asking again.
        var drawn = Components.Chat.TurnLayout.Rows(_messagesStore.State.MessagesByTopic.GetValueOrDefault(action.TopicId, []));
        if (Components.Chat.MessageActionsLogic.EndsUnnamed(drawn) && _topicsStore.State.Find(action.TopicId) is { } topic)
        {
            await _streamingService.CatchUpWithHistoryAsync(topic);
        }

        _dispatcher.Dispatch(new RemoveTrailingErrors(action.TopicId));

        var messages = _messagesStore.State.MessagesByTopic.GetValueOrDefault(action.TopicId, []);

        // What failed was a Continue, or a turn that failed after it said or did something (kept as cut
        // off): the conversation now ends on a cut-off reply, and it is carried on, since sending the
        // question again would answer it twice and run its tools again.
        if (Components.Chat.MessageActionsLogic.EndsCutOff(Components.Chat.TurnLayout.Rows(messages)))
        {
            _dispatcher.Dispatch(new ContinueReply(action.TopicId));
            return;
        }

        var lastUserMessage = messages.LastOrDefault(m => m.Role == "user");
        if (lastUserMessage is not null)
        {
            // The failed message is sent again in its own place, as the agent's conversation keeps it
            // once (a retry replaces the failed turn there), so it is taken back before it is resent.
            if (ReferenceEquals(messages[^1], lastUserMessage))
            {
                _dispatcher.Dispatch(new RemoveLastMessage(action.TopicId));
            }

            // With its files. A message can now be nothing but attachments, so re-sending the
            // text alone would ask the model about a picture it was never given. None is still its
            // own, never "whatever the composer holds": the composer's files wait for its own send.
            _dispatcher.Dispatch(new SendMessage(
                action.TopicId, lastUserMessage.Content, lastUserMessage.Attachments ?? []));
        }
    }

    public void Dispose()
    {
        _sendMessageRegistration.Dispose();
        _cancelStreamingRegistration.Dispose();
        _retryLastMessageRegistration.Dispose();
        _retryRefusedRegistration.Dispose();
        _sendRerunRegistration.Dispose();
        _continueRegistration.Dispose();
    }
}
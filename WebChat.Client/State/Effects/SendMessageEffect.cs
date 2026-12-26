using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Helpers;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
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
    private readonly NewConversation _newConversation;
    private readonly OpenConversation _openConversation;
    private readonly IStreamingService _streamingService;
    private readonly TopicStreams _topicStreams;
    private readonly ITopicService _topicService;
    private readonly IChatMessagingService _messagingService;
    private readonly IChatLiveConnection _liveConnection;
    private readonly ConnectionStore _connectionStore;
    private readonly TimeProvider _timeProvider;
    private readonly UserIdentityStore _userIdentityStore;
    private readonly ComposerStore _composerStore;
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
        NewConversation newConversation,
        OpenConversation openConversation,
        IStreamingService streamingService,
        TopicStreams topicStreams,
        ITopicService topicService,
        IChatMessagingService messagingService,
        IChatLiveConnection liveConnection,
        ConnectionStore connectionStore,
        UserIdentityStore userIdentityStore,
        ComposerStore composerStore,
        TimeProvider timeProvider,
        ILogger<SendMessageEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _messagesStore = messagesStore;
        _sessionService = sessionService;
        _newConversation = newConversation;
        _openConversation = openConversation;
        _streamingService = streamingService;
        _topicStreams = topicStreams;
        _topicService = topicService;
        _messagingService = messagingService;
        _liveConnection = liveConnection;
        _connectionStore = connectionStore;
        _timeProvider = timeProvider;
        _userIdentityStore = userIdentityStore;
        _composerStore = composerStore;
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
        // Before anything is waited for: the words are for what is open now.
        var asked = _openConversation.Shown;
        if (!await WaitOutAnInterruptionAsync(action))
        {
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            GiveBack(action);
            return;
        }

        try
        {
            await SendAsync(action, asked);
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

    private async Task SendAsync(SendMessage action, OpenConversation.Place asked)
    {
        // Read before the send, which is what clears the composer: the bubble the person sees
        // has to carry what they attached. A retry brings its own, because the message it is
        // re-sending emptied the composer when it first went out.
        var attached = action.Attachments
            ?? ComposerSelectors.References(
                ComposerSelectors.Ready(_composerStore.State.For(action.TopicId)))
            ?? [];

        if (await ConversationForAsync(action, asked) is not { } topic)
        {
            return;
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

        var sent = MessageSent.Of(topic.TopicId, action.Message, senderId, attached);
        _dispatcher.Dispatch(sent);

        // Delegate to streaming service (handles stream reuse internally). Awaited so a fault
        // opening the send lands in the catch above; the call returns once the stream is open,
        // not when the reply completes.
        await (action.Spoken
            ? _streamingService.SendSpokenAsync(topic, action.Message, sent.SentAs)
            : _streamingService.SendMessageAsync(topic, action.Message, sent.SentAs, action.Attachments));
    }

    // Null when the words went nowhere. Nothing is drawn for them yet, so they go back where the hub
    // refuses the conversation as where it could not be asked.
    private async Task<StoredTopic?> ConversationForAsync(SendMessage action, OpenConversation.Place asked)
    {
        try
        {
            return string.IsNullOrEmpty(action.TopicId)
                ? await StartConversationAsync(action, asked)
                : await OpenConversationAsync(action, action.TopicId);
        }
        catch (HubException refused)
        {
            _dispatcher.Dispatch(new ShowError(HubRefusal.MessageOf(refused)));
            GiveBack(action);
            return null;
        }
    }

    private async Task<StoredTopic?> StartConversationAsync(SendMessage action, OpenConversation.Place asked)
    {
        var start = await _newConversation.StartWithWordsAsync(action.Message, asked);

        // A server that refuses is live and has answered, and stays as silent as it is today; a start
        // that could not be made says so once.
        if (start is ConversationStart.NotLive)
        {
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            GiveBack(action);
        }

        return (start as ConversationStart.Started)?.Topic;
    }

    private async Task<StoredTopic?> OpenConversationAsync(SendMessage action, string topicId)
    {
        var topic = _topicsStore.State.Find(topicId)
                    ?? throw new InvalidOperationException($"No topic {topicId} to send in.");
        RenameFromOpeningText(topic, action.Message);

        if (await HasSessionAsync(topic) && await HasTheHubsCopyAsync(topic))
        {
            return topic;
        }

        GiveBack(action);
        return null;
    }

    // The app opens on the device's copy of the last conversation, and the person may type at
    // once. What they send goes onto the conversation as the hub has it: sent onto the copy,
    // the copy could not be replaced after without taking the message off the page.
    private async Task<bool> HasTheHubsCopyAsync(StoredTopic topic)
    {
        if (!_messagesStore.State.For(topic.TopicId).IsTheDevicesCopy)
        {
            return true;
        }

        var history = await _topicService.GetHistoryAsync(topic.AgentId, topic.ChatId, topic.ThreadId);
        if (!history.IsLive)
        {
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            return false;
        }

        if (_messagesStore.State.For(topic.TopicId).IsTheDevicesCopy)
        {
            _dispatcher.Dispatch(MessagesLoaded.Of(topic.TopicId, history.Value!));
        }

        return true;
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
    private void RenameFromOpeningText(StoredTopic topic, string message)
    {
        var opening = _messagesStore.State.MessagesByTopic.GetValueOrDefault(topic.TopicId, []).Count == 0;

        if (topic.NameFromFile && opening && !string.IsNullOrWhiteSpace(message))
        {
            _dispatcher.Dispatch(new RenameTopic(topic.TopicId, NewConversation.NamedAfter(message)));
        }
    }

    // The message is shown already: nothing is drawn for it, and the reply streams in under it.
    private Task HandleSendRerunAsync(SendRerun action) =>
        AskAgainAsync(action.TopicId, topic =>
            _streamingService.RerunAsync(topic, action.Message, action.RerunOf, action.ConfigPatch, action.Attachments));

    // Continue's ask is hidden, so nothing is drawn for it: the reply streams on under the one it carries on.
    private Task HandleContinueAsync(string topicId) => AskAgainAsync(topicId, _streamingService.ContinueAsync);

    private async Task AskAgainAsync(string topicId, Func<StoredTopic, Task> ask)
    {
        try
        {
            if (_topicsStore.State.Find(topicId) is { } topic && await HasSessionAsync(topic))
            {
                await ask(topic);
            }
        }
        catch (HubException refused)
        {
            _dispatcher.Dispatch(new ShowError(HubRefusal.MessageOf(refused)));
        }
    }

    // False, and the person told, where the hub could not be asked. A refusal is gone on from: what is
    // then asked of the hub is refused in its own words.
    private async Task<bool> HasSessionAsync(StoredTopic topic)
    {
        if (await _sessionService.EnsureCurrentAsync(topic) != SessionStart.NotLive)
        {
            return true;
        }

        _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
        return false;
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
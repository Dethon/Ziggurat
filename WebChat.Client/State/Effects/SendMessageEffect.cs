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

namespace WebChat.Client.State.Effects;

// What the person asks of a conversation: words sent, a reply stopped, tried again or carried on. Which conversation
// the words go to is settled here; how they reach the hub is TurnSender's.
public sealed class SendMessageEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly NewConversation _newConversation;
    private readonly OpenConversation _openConversation;
    private readonly TurnSender _turns;
    private readonly SendHold _hold;
    private readonly IStreamResumeService _replies;
    private readonly TopicStreams _topicStreams;
    private readonly ITopicService _topicService;
    private readonly IChatMessagingService _messagingService;
    private readonly ConnectionStore _connectionStore;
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
        NewConversation newConversation,
        OpenConversation openConversation,
        TurnSender turns,
        SendHold hold,
        IStreamResumeService replies,
        TopicStreams topicStreams,
        ITopicService topicService,
        IChatMessagingService messagingService,
        ConnectionStore connectionStore,
        ILogger<SendMessageEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _messagesStore = messagesStore;
        _newConversation = newConversation;
        _openConversation = openConversation;
        _turns = turns;
        _hold = hold;
        _replies = replies;
        _topicStreams = topicStreams;
        _topicService = topicService;
        _messagingService = messagingService;
        _connectionStore = connectionStore;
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
            AskAgain(action.TopicId, topic =>
                _turns.RerunAsync(topic, action.Message, action.RerunOf, action.ConfigPatch, action.Attachments)));
        _continueRegistration = dispatcher.RegisterHandler<ContinueReply>(action =>
            AskAgain(action.TopicId, _turns.ContinueAsync));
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
        // Before anything is waited for: the words are for what is open now, after those said there before them.
        var asked = _openConversation.Shown;
        using var place = string.IsNullOrEmpty(action.TopicId) ? null : _turns.TakePlace(action.TopicId);

        // Only a send made while the page already knows it is not live waits here: on a live one this costs
        // nothing, not even the probe.
        if (_connectionStore.State.Status != ConnectionStatus.Connected
            && !await _hold.OutlastAsync(() => Task.FromResult(true), action.Message))
        {
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            GiveBack(action);
            return;
        }

        try
        {
            if (await ConversationForAsync(action, asked) is { } topic)
            {
                using var taken = place ?? _turns.TakePlace(topic.TopicId);
                await _turns.SendAsync(taken, topic, action.Message, action.Attachments, action.Spoken);
            }
        }
        catch
        {
            // Said as the not-live branches say it: the send came to nothing. The rethrow is what LogFaults observes.
            _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
            throw;
        }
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

        if (await HasTheHubsCopyAsync(topic))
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

    // The send took the words out of the composer, and they went nowhere: they go back where they were typed, as
    // a stop's returned messages do. What the composer held beside them never left it.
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

    private void AskAgain(string topicId, Func<StoredTopic, Task> ask)
    {
        if (_topicsStore.State.Find(topicId) is { } topic)
        {
            ask(topic).LogFaults(_logger, nameof(AskAgain));
        }
    }

    private async Task HandleRetryLastMessageAsync(RetryLastMessage action)
    {
        // Retried before the page read the history again: the words the failed turn drew may be kept, cut
        // off, or not kept at all, which decides between carrying it on and asking again.
        var drawn = Components.Chat.TurnLayout.Rows(_messagesStore.State.MessagesByTopic.GetValueOrDefault(action.TopicId, []));
        if (Components.Chat.MessageActionsLogic.EndsUnnamed(drawn) && _topicsStore.State.Find(action.TopicId) is { } topic)
        {
            await _replies.CatchUpWithHistoryAsync(topic);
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
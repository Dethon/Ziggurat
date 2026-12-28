using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// What the person asks of a conversation: words sent, a reply stopped, tried again or carried on. What becomes of a
// turn asked for is TurnSender's from here.
public sealed class SendMessageEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly ConversationReads _reads;
    private readonly TopicStreams _topicStreams;
    private readonly IChatMessagingService _messagingService;
    private readonly ILogger<SendMessageEffect> _logger;
    private readonly IReadOnlyList<IDisposable> _registrations;

    public SendMessageEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        MessagesStore messagesStore,
        TurnSender turns,
        ConversationReads reads,
        TopicStreams topicStreams,
        IChatMessagingService messagingService,
        ILogger<SendMessageEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _messagesStore = messagesStore;
        _reads = reads;
        _topicStreams = topicStreams;
        _messagingService = messagingService;
        _logger = logger;

        _registrations =
        [
            dispatcher.RegisterHandler<SendMessage>(action =>
                turns.SendAsync(action.TopicId, action.Message, action.Attachments, retryOf: action.RetryOf)
                    .LogFaults(logger, nameof(SendMessage))),
            dispatcher.RegisterHandler<SendRerun>(action =>
                turns.RerunAsync(action.TopicId, action.Message, action.RerunOf, action.ConfigPatch, action.Attachments)
                    .LogFaults(logger, nameof(SendRerun))),
            dispatcher.RegisterHandler<ContinueReply>(action =>
                turns.ContinueAsync(action.TopicId).LogFaults(logger, nameof(ContinueReply))),
            dispatcher.RegisterHandler<CancelStreaming>(action =>
                HandleCancelStreamingAsync(action.TopicId).LogFaults(logger, nameof(CancelStreaming))),
            dispatcher.RegisterHandler<RetryLastMessage>(action =>
                HandleRetryLastMessageAsync(action).LogFaults(logger, nameof(RetryLastMessage))),

            // Not taken back first, as the last message is: turns followed it, and the conversation keeps a
            // failed turn where it was once another follows, so the message goes again where a new one goes.
            dispatcher.RegisterHandler<RetryRefused>(action =>
                dispatcher.Dispatch(new SendMessage(action.TopicId, action.Refused.Content, action.Refused.Attachments ?? [])))
        ];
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

    private async Task HandleRetryLastMessageAsync(RetryLastMessage action)
    {
        // Retried before the page read the history again: the words the failed turn drew may be kept, cut
        // off, or not kept at all, which decides between carrying it on and asking again.
        var drawn = Components.Chat.TurnLayout.Rows(_messagesStore.State.MessagesByTopic.GetValueOrDefault(action.TopicId, []));
        if (Components.Chat.MessageActionsLogic.EndsUnnamed(drawn) && _topicsStore.State.Find(action.TopicId) is { } topic)
        {
            try
            {
                await _reads.CatchUpAsync(topic);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Topic {TopicId} was not read before its last message was tried again", topic.TopicId);
            }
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
                action.TopicId, lastUserMessage.Content, lastUserMessage.Attachments ?? [],
                RetryOf: lastUserMessage.EntryId ?? lastUserMessage.CorrelationId));
        }
    }

    public void Dispose()
    {
        foreach (var registration in _registrations)
        {
            registration.Dispose();
        }
    }
}
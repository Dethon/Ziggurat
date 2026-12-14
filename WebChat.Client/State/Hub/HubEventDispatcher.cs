using Domain.DTOs.WebChat;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Alert;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Question;
using WebChat.Client.State.Queue;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace WebChat.Client.State.Hub;

public sealed class HubEventDispatcher(
    IDispatcher dispatcher,
    TopicsStore topicsStore,
    TopicStreams topicStreams,
    IMessagePipeline pipeline,
    UserIdentityStore identityStore) : IHubEventDispatcher
{
    public void HandleHistoryChanged(HistoryChangedNotification notification) =>
        dispatcher.Dispatch(new HistoryChanged(notification.TopicId));

    public void HandleQueueChanged(QueueChangedNotification notification) =>
        dispatcher.Dispatch(new QueueChanged(notification));

    public void HandleQueueReturned(QueueReturnedNotification notification)
    {
        if (notification.Unshared)
        {
            dispatcher.Dispatch(new QueueUnshared(notification.TopicId, notification.CorrelationIds));
            return;
        }

        dispatcher.Dispatch(new QueueReturned(notification.TopicId, notification.CorrelationIds));
    }

    public void HandleTopicChanged(TopicChangedNotification notification)
    {
        switch (notification.ChangeType)
        {
            // Whether the list shows it is the store's to say (TopicsState.Lists), as for every row.
            case TopicChangeType.Created when notification.Topic is not null:
                if (MaySee(notification.Topic))
                {
                    dispatcher.Dispatch(new AddTopic(StoredTopic.FromMetadata(AsRead(notification.Topic))));
                }

                break;
            // Sharing and unsharing are told to the whole space, so the same news adds a row for
            // whoever may now see the topic and takes it from whoever no longer may.
            // A topic they still see but whose list leaves it out loses its row there and stays open.
            case TopicChangeType.Updated when notification.Topic is not null && MaySee(notification.Topic):
                dispatcher.Dispatch(new UpdateTopic(StoredTopic.FromMetadata(AsRead(notification.Topic))));
                break;
            case TopicChangeType.Updated when notification.Topic is not null:
                dispatcher.Dispatch(new RemoveTopic(notification.TopicId));
                break;
            case TopicChangeType.Deleted:
                dispatcher.Dispatch(new RemoveTopic(notification.TopicId));
                break;
            default:
                throw new ArgumentOutOfRangeException(
                    nameof(notification),
                    notification.ChangeType,
                    "Invalid TopicChangeType or missing Topic");
        }
    }

    // News of a topic goes to everyone who may see it, carrying each person's read position: this
    // page counts its own person's.
    private TopicMetadata AsRead(TopicMetadata topic) => topic.ReadFor(identityStore.State.SignedIn?.UserId);

    // Until the accounts service has answered, the server's own audience is the only rule. Seeing it
    // and listing it are apart: one they may no longer see is closed (RemoveTopic), one the list's
    // filter leaves out only loses its row (TopicsState.Lists).
    private bool MaySee(TopicMetadata topic) =>
        identityStore.State.SignedIn?.Viewer is not { } viewer || viewer.Sees(topic);

    // Reporting the push is all this type does. Deciding whether to resume the stream or just
    // mark it started belongs to StreamResumeEffect — resuming is a hub call, and a dispatcher
    // that made one would depend on the services that reach back through the live connection.
    public void HandleStreamStarted(StreamStartedNotification notification)
    {
        dispatcher.Dispatch(new RemoteStreamStarted(notification.TopicId));

        // A reply opening somewhere in the space is the one thing every client is told about a
        // conversation it may not be holding. It is what brings a row bumped from below the
        // cursor to the top of a list that would otherwise never page back to it.
        dispatcher.Dispatch(new RefreshTopicList());
    }

    // Taking the prompt off screen is all this is. What the approval let through arrives on the
    // topic's stream like the rest of the reply.
    public void HandleApprovalResolved(ApprovalResolvedNotification notification) =>
        dispatcher.Dispatch(new ApprovalResolved(notification.ApprovalId, notification.AnsweredElsewhere));

    // Shown apart from any topic's prompts, even when the hub names the topic it is about: a topic
    // caught up says only what was asked in it, and this was asked somewhere else.
    public void HandleApprovalOffered(ApprovalOfferedNotification notification) =>
        dispatcher.Dispatch(new ShowApproval(null, notification.Request));

    // Told on whichever topic this page is: kept under its own topic, where it marks the row until the
    // topic is opened and it is drawn as a card. The same question off the topic's stream lands on itself.
    public void HandleQuestionAsked(QuestionWaitingNotification notification) =>
        dispatcher.Dispatch(new ShowQuestion(notification.TopicId, notification.Asked));

    // The model's question is over, whoever answered it or whatever ended it: its card goes.
    public void HandleQuestionResolved(QuestionResolvedNotification notification) =>
        dispatcher.Dispatch(new QuestionResolved(notification.QuestionId));

    // A timer ringing for this person rings here whatever topic or space is open: it was set for
    // them, not for a conversation.
    public void HandleAlertOffered(AlertOfferedNotification notification) =>
        dispatcher.Dispatch(new AlertRang(notification));

    public void HandleAlertSettled(AlertSettledNotification notification) =>
        dispatcher.Dispatch(new AlertEnded(notification.AlertId));

    // The push names no agents, since every household is shown its own: asking the hub for this one's
    // is a hub call, which is an effect's to make.
    public void HandleAgentsUpdated(AgentsUpdatedNotification notification) =>
        dispatcher.Dispatch(new AgentsUpdated());

    public void HandleAccessChanged(AccessChangedNotification notification) =>
        dispatcher.Dispatch(new AccessChanged());

    public void HandleUserMessage(UserMessageNotification notification)
    {
        var currentTopic = topicsStore.State.SelectedTopicId;
        if (currentTopic != notification.TopicId)
        {
            return;
        }

        // Skip if this message was sent by this browser instance
        // (we already added it locally in SendMessageEffect)
        if (pipeline.WasSentByThisClient(notification.CorrelationId))
        {
            return;
        }

        // This is the authoritative place to add OTHER users' messages because we have the
        // correlationId to check whether this client sent it — stream chunks do not carry one.
        // The agent's half-written text is closed off first so the two do not merge into one
        // bubble; on a topic with no reply in flight that does nothing.
        topicStreams.FinalizeCurrent(notification.TopicId);

        dispatcher.Dispatch(new AddMessage(notification.TopicId, new ChatMessageModel
        {
            Role = "user",
            Content = notification.Content,
            SenderId = notification.SenderId,
            Timestamp = notification.Timestamp
        }));
    }
}
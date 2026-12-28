using Domain.DTOs.WebChat;

namespace WebChat.Client.State.Hub;

public interface IHubEventDispatcher
{
    void HandleTopicChanged(TopicChangedNotification notification);
    void HandleStreamStarted(StreamStartedNotification notification);
    void HandleApprovalAsked(ApprovalAskedNotification notification);
    void HandleApprovalResolved(ApprovalResolvedNotification notification);
    void HandleApprovalOffered(ApprovalOfferedNotification notification);
    void HandleApprovalsWaived(ApprovalsWaivedNotification notification);
    void HandleQuestionAsked(QuestionWaitingNotification notification);
    void HandleQuestionResolved(QuestionResolvedNotification notification);
    void HandleAlertOffered(AlertOfferedNotification notification);
    void HandleAlertSettled(AlertSettledNotification notification);
    void HandleAgentsUpdated(AgentsUpdatedNotification notification);

    void HandleAccessChanged(AccessChangedNotification notification);

    void HandleHistoryChanged(HistoryChangedNotification notification);

    void HandleStopSettled(StopSettledNotification notification);

    void HandleQueueChanged(QueueChangedNotification notification);

    void HandleQueueReturned(QueueReturnedNotification notification);
}
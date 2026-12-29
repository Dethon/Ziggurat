using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;
using WebChat.Client.State.Hub;

namespace WebChat.Client.Services;

public sealed class HubEventBinder(IHubEventDispatcher hubEventDispatcher) : IHubEventBinder
{
    public IDisposable Bind(IChatHubConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        return new Registrations(
        [
            connection.On<TopicChangedNotification>(
                "OnTopicChanged", hubEventDispatcher.HandleTopicChanged),
            connection.On<TopicChangedNotification>(
                "OnSideChatChanged", hubEventDispatcher.HandleTopicChanged),
            connection.On<StreamStartedNotification>(
                "OnStreamStarted", hubEventDispatcher.HandleStreamStarted),
            connection.On<ApprovalAskedNotification>(
                "OnApprovalAsked", hubEventDispatcher.HandleApprovalAsked),
            connection.On<ApprovalResolvedNotification>(
                "OnApprovalResolved", hubEventDispatcher.HandleApprovalResolved),
            connection.On<ApprovalOfferedNotification>(
                "OnApprovalOffered", hubEventDispatcher.HandleApprovalOffered),
            connection.On<ApprovalsWaivedNotification>(
                "OnApprovalsWaived", hubEventDispatcher.HandleApprovalsWaived),
            connection.On<QuestionWaitingNotification>(
                "OnQuestionAsked", hubEventDispatcher.HandleQuestionAsked),
            connection.On<QuestionResolvedNotification>(
                "OnQuestionResolved", hubEventDispatcher.HandleQuestionResolved),
            connection.On<AlertOfferedNotification>(
                "OnAlertOffered", hubEventDispatcher.HandleAlertOffered),
            connection.On<AlertSettledNotification>(
                "OnAlertSettled", hubEventDispatcher.HandleAlertSettled),
            connection.On<AgentsUpdatedNotification>(
                "OnAgentsUpdated", hubEventDispatcher.HandleAgentsUpdated),
            connection.On<AccessChangedNotification>(
                "OnAccessChanged", hubEventDispatcher.HandleAccessChanged),
            connection.On<HistoryChangedNotification>(
                "OnHistoryChanged", hubEventDispatcher.HandleHistoryChanged),
            connection.On<StopSettledNotification>(
                "OnStopSettled", hubEventDispatcher.HandleStopSettled),
            connection.On<QueueChangedNotification>(
                "OnQueueChanged", hubEventDispatcher.HandleQueueChanged),
            connection.On<QueueReturnedNotification>(
                "OnQueueReturned", hubEventDispatcher.HandleQueueReturned)
        ]);
    }

    private sealed class Registrations(IReadOnlyList<IDisposable> registrations) : IDisposable
    {
        public void Dispose() => registrations.ToList().ForEach(registration => registration.Dispose());
    }
}
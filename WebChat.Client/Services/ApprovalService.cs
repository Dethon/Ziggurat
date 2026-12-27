using Domain.DTOs;
using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;

namespace WebChat.Client.Services;

public sealed class ApprovalService(IChatLiveConnection liveConnection) : IApprovalService
{
    public Task<HubResult<bool>> RespondToApprovalAsync(string approvalId, ToolApprovalResult result) =>
        liveConnection.InvokeAsync<bool>("RespondToApprovalAsync", approvalId, result);

    public Task<HubResult<IReadOnlyList<ToolApprovalRequestMessage>>> GetPendingApprovalsForTopicAsync(string topicId) =>
        liveConnection.InvokeAsync<IReadOnlyList<ToolApprovalRequestMessage>>("GetPendingApprovalsForTopic", topicId);

    public Task<HubResult<IReadOnlyList<ToolApprovalRequestMessage>>> GetOfferedApprovalsAsync() =>
        liveConnection.InvokeAsync<IReadOnlyList<ToolApprovalRequestMessage>>("GetOfferedApprovals");

    public Task<HubResult<bool>> AnswerQuestionAsync(string questionId, string answer) =>
        liveConnection.InvokeAsync<bool>("AnswerQuestion", questionId, answer);

    public Task<HubResult<IReadOnlyList<QuestionAskedMessage>>> GetPendingQuestionsForTopicAsync(string topicId) =>
        liveConnection.InvokeAsync<IReadOnlyList<QuestionAskedMessage>>("GetPendingQuestionsForTopic", topicId);

    public Task<HubResult<IReadOnlyList<QuestionWaitingNotification>>> GetWaitingQuestionsAsync() =>
        liveConnection.InvokeAsync<IReadOnlyList<QuestionWaitingNotification>>("GetWaitingQuestions");
}
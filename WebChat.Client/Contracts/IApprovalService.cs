using Domain.DTOs;
using Domain.DTOs.WebChat;

namespace WebChat.Client.Contracts;

public interface IApprovalService
{
    Task<HubResult<bool>> RespondToApprovalAsync(string approvalId, ToolApprovalResult result);
    Task<HubResult<ToolApprovalRequestMessage>> GetPendingApprovalForTopicAsync(string topicId);
    Task<HubResult<IReadOnlyList<ToolApprovalRequestMessage>>> GetOfferedApprovalsAsync();

    // The model's own questions for the turn's person, which the hub keeps beside its approvals.
    Task<HubResult<bool>> AnswerQuestionAsync(string questionId, string answer);
    Task<HubResult<IReadOnlyList<QuestionAskedMessage>>> GetPendingQuestionsForTopicAsync(string topicId);
}
using Domain.DTOs;
using Domain.DTOs.WebChat;

namespace WebChat.Client.Contracts;

public interface IApprovalService
{
    Task<HubResult<bool>> RespondToApprovalAsync(string approvalId, ToolApprovalResult result);
    Task<HubResult<IReadOnlyList<ToolApprovalRequestMessage>>> GetPendingApprovalsForTopicAsync(string topicId);
    Task<HubResult<IReadOnlyList<ToolApprovalRequestMessage>>> GetOfferedApprovalsAsync();

    // Whether this page's person waived a conversation's approvals, theirs alone in a shared one too.
    Task<HubResult<bool>> GetApprovalsWaivedAsync(string agentId, long chatId, string topicId);
    Task<HubResult<Nothing>> SetApprovalsWaivedAsync(string agentId, long chatId, string topicId, bool waived);

    // Every question waiting in a topic this page's person may see, whichever topic is open.
    Task<HubResult<IReadOnlyList<QuestionWaitingNotification>>> GetWaitingQuestionsAsync();

    // The model's own questions for the turn's person, which the hub keeps beside its approvals.
    Task<HubResult<bool>> AnswerQuestionAsync(string questionId, string answer);
    Task<HubResult<IReadOnlyList<QuestionAskedMessage>>> GetPendingQuestionsForTopicAsync(string topicId);
}
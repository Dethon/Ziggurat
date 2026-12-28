using Domain.DTOs;
using Domain.DTOs.Channel;

namespace Domain.Contracts;

public interface IToolApprovalHandler
{
    Task<ToolApprovalResult> RequestApprovalAsync(ApprovalAsk ask, CancellationToken cancellationToken);

    // Whether the turn's person waived this conversation's approvals (IApprovalWaivers), so nothing is asked of
    // them. A handler that keeps no waivers waives nothing.
    Task<bool> AreApprovalsWaivedAsync(
        string conversationId, ConversationContext? turn, CancellationToken cancellationToken) => Task.FromResult(false);

    // The model's own question for the turn's person (QuestionAsk), answered in their words. Null is
    // nobody answered — nobody could be asked, or nobody did — which is also what a handler with
    // nobody behind it says.
    Task<string?> AskQuestionAsync(QuestionAsk ask, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(null);

    // Whether a file the turn shows its person (file_show) has anywhere to go where the turn delivers. A
    // handler with no channel behind it refuses nothing.
    Task<bool> TakesFilesAsync(ConversationContext? turn, CancellationToken cancellationToken) => Task.FromResult(true);
}
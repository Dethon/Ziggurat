using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

public interface IApprovalService
{
    Task<string> RequestApprovalAsync(RequestApprovalParams p, Account? asker = null, CancellationToken ct = default);
    Task NotifyAutoApprovedAsync(RequestApprovalParams p);
    Task<string> OfferApprovalAsync(OfferApprovalParams p, CancellationToken ct = default);
    Task SettleApprovalAsync(string approvalId, ToolApprovalResult result);
    Task RespondToApprovalAsync(string approvalId, string result);
    Task<QuestionAnswer> AskQuestionAsync(
        AskQuestionParams p, Account? asker = null, CancellationToken ct = default, string? agentId = null);

    IReadOnlyList<(string TopicId, TopicMetadata? Held, QuestionAskedMessage Asked)> WaitingQuestions();
}
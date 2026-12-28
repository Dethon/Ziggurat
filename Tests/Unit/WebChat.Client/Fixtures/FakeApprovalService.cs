using Domain.DTOs;
using Domain.DTOs.WebChat;
using WebChat.Client.Contracts;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed class FakeApprovalService : IApprovalService
{
    private readonly Dictionary<string, List<ToolApprovalRequestMessage>> _pendingApprovals = new();
    private readonly List<(string ApprovalId, ToolApprovalResult Result)> _responses = new();

    public void SetPendingApproval(string topicId, ToolApprovalRequestMessage approval)
    {
        _pendingApprovals[topicId] = [.. _pendingApprovals.GetValueOrDefault(topicId, []), approval];
    }

    public void ClearPendingApproval(string topicId)
    {
        _pendingApprovals.Remove(topicId);
    }

    public IReadOnlyList<(string ApprovalId, ToolApprovalResult Result)> Responses => _responses;

    // Set to answer not live for every call, the way a transport between connections does.
    public bool NotLive { get; set; }

    public Task<HubResult<bool>> RespondToApprovalAsync(string approvalId, ToolApprovalResult result)
    {
        if (NotLive)
        {
            return Task.FromResult(HubResult<bool>.NotLive);
        }

        _responses.Add((approvalId, result));
        return Task.FromResult(HubResult<bool>.Answered(true));
    }

    // The topics whose approvals were waived.
    public HashSet<string> Waived { get; } = [];

    public Task<HubResult<bool>> GetApprovalsWaivedAsync(string agentId, long chatId, string topicId) =>
        Task.FromResult(NotLive ? HubResult<bool>.NotLive : HubResult<bool>.Answered(Waived.Contains(topicId)));

    public Task<HubResult<Nothing>> SetApprovalsWaivedAsync(string agentId, long chatId, string topicId, bool waived)
    {
        if (NotLive)
        {
            return Task.FromResult(HubResult<Nothing>.NotLive);
        }

        _ = waived ? Waived.Add(topicId) : Waived.Remove(topicId);
        return Task.FromResult(HubResult<Nothing>.Answered(default));
    }

    public List<ToolApprovalRequestMessage> Offered { get; } = [];

    public Task<HubResult<IReadOnlyList<ToolApprovalRequestMessage>>> GetOfferedApprovalsAsync() =>
        Task.FromResult(NotLive
            ? HubResult<IReadOnlyList<ToolApprovalRequestMessage>>.NotLive
            : HubResult<IReadOnlyList<ToolApprovalRequestMessage>>.Answered([.. Offered]));

    public Dictionary<string, List<QuestionAskedMessage>> PendingQuestions { get; } = [];

    public Task<HubResult<IReadOnlyList<QuestionWaitingNotification>>> GetWaitingQuestionsAsync() =>
        RefusesQuestionReads
            ? Task.FromException<HubResult<IReadOnlyList<QuestionWaitingNotification>>>(
                new Microsoft.AspNetCore.SignalR.HubException("Method does not exist."))
            : Task.FromResult(NotLive
                ? HubResult<IReadOnlyList<QuestionWaitingNotification>>.NotLive
                : HubResult<IReadOnlyList<QuestionWaitingNotification>>.Answered(
                [
                    .. PendingQuestions.SelectMany(topic => topic.Value.Select(asked => new QuestionWaitingNotification(topic.Key, asked)))
                ]));

    // A hub that refuses the read, as one older than the page does a method it does not have.
    public bool RefusesQuestionReads { get; set; }

    public List<(string QuestionId, string Answer)> Answers { get; } = [];

    public Task<HubResult<bool>> AnswerQuestionAsync(string questionId, string answer)
    {
        if (NotLive)
        {
            return Task.FromResult(HubResult<bool>.NotLive);
        }

        Answers.Add((questionId, answer));
        return Task.FromResult(HubResult<bool>.Answered(true));
    }

    public Task<HubResult<IReadOnlyList<QuestionAskedMessage>>> GetPendingQuestionsForTopicAsync(string topicId) =>
        RefusesQuestionReads
            ? Task.FromException<HubResult<IReadOnlyList<QuestionAskedMessage>>>(
                new Microsoft.AspNetCore.SignalR.HubException("Method does not exist."))
            : Task.FromResult(NotLive
            ? HubResult<IReadOnlyList<QuestionAskedMessage>>.NotLive
            : HubResult<IReadOnlyList<QuestionAskedMessage>>.Answered([.. PendingQuestions.GetValueOrDefault(topicId, [])]));

    // Topics deleted, or no longer this person's to see.
    public HashSet<string> RefusedTopics { get; } = [];

    public Task<HubResult<IReadOnlyList<ToolApprovalRequestMessage>>> GetPendingApprovalsForTopicAsync(string topicId) =>
        RefusedTopics.Contains(topicId)
            ? Task.FromException<HubResult<IReadOnlyList<ToolApprovalRequestMessage>>>(
                new Microsoft.AspNetCore.SignalR.HubException(TopicRefusals.NoSuchConversation))
            : Task.FromResult(NotLive
                ? HubResult<IReadOnlyList<ToolApprovalRequestMessage>>.NotLive
                : HubResult<IReadOnlyList<ToolApprovalRequestMessage>>.Answered(
                    [.. _pendingApprovals.GetValueOrDefault(topicId, [])]));
}
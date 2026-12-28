using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

public sealed partial class ChatHub
{
    public async Task SubscribePush(PushSubscriptionDto subscription)
    {
        ValidateSubscription(subscription);

        await pushSubscriptionStore.SaveAsync(SignedIn.Account, subscription with { SessionId = SignedIn.SessionId },
            CurrentSpaceSlug ?? "default");
    }

    public async Task ReplacePushSubscription(PushSubscriptionDto subscription, string oldEndpoint)
    {
        ValidateSubscription(subscription);

        if (string.IsNullOrWhiteSpace(oldEndpoint))
        {
            throw new HubException("Old endpoint is required for replacement.");
        }

        await pushSubscriptionStore.SaveAsync(SignedIn.Account, subscription with { SessionId = SignedIn.SessionId },
            CurrentSpaceSlug ?? "default", replacingEndpoint: oldEndpoint);
    }

    public async Task UnsubscribePush(string endpoint)
    {
        await pushSubscriptionStore.RemoveAsync(SignedIn.UserId, endpoint);
    }

    private static void ValidateSubscription(PushSubscriptionDto subscription)
    {
        if (string.IsNullOrWhiteSpace(subscription.Endpoint)
            || !Uri.TryCreate(subscription.Endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != "https")
        {
            throw new HubException("Endpoint must be a valid HTTPS URL.");
        }

        if (string.IsNullOrWhiteSpace(subscription.P256dh) || string.IsNullOrWhiteSpace(subscription.Auth))
        {
            throw new HubException("P256dh and Auth keys are required.");
        }
    }

    public async Task<bool> RespondToApprovalAsync(string approvalId, ToolApprovalResult result)
    {
        var topic = await ApprovalTopicAsync(approvalId);
        var mayAnswer = approvalService.AskerOf(approvalId) is { } asker
            ? asker == SignedIn.Account
            : topic is null || MayAnswerIn(topic);
        if (!mayAnswer)
        {
            return false;
        }

        // Fire and forget: the approval service resolves the TCS.
        _ = approvalService.RespondToApprovalAsync(approvalId, result.ToString());
        return true;
    }

    // Whether the caller waived this conversation's approvals: their own, whoever else is in it.
    public async Task<bool> GetApprovalsWaived(
        string agentId, long chatId, string topicId, [FromServices] IApprovalWaivers waivers)
    {
        var stored = await StoredTopicAsync(agentId, chatId, topicId);
        RequireSees(stored);
        return await waivers.IsWaivedAsync(ConversationOf(stored), SignedIn.Account, Context.ConnectionAborted);
    }

    // It covers the turns acting for the caller alone, so whoever may take one here may waive for their own.
    public async Task SetApprovalsWaived(
        string agentId, long chatId, string topicId, bool waived, [FromServices] IApprovalWaivers waivers)
    {
        var stored = await StoredTopicAsync(agentId, chatId, topicId);
        RequireMayContinue(stored);
        await waivers.SetAsync(ConversationOf(stored), SignedIn.Account, waived, CancellationToken.None);
        await hubSender.SendToGroupAsync(
            TopicAudience.Account(SignedIn.UserId), "OnApprovalsWaived", new ApprovalsWaivedNotification(topicId, waived));
    }

    private async Task<TopicMetadata> StoredTopicAsync(string agentId, long chatId, string topicId) =>
        await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId)
        ?? throw new HubException(NoSuchConversation);

    private static string ConversationOf(TopicMetadata topic) =>
        new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId;

    // For a page that was not open when another channel asked.
    public IReadOnlyList<ToolApprovalRequestMessage> GetOfferedApprovals() =>
        approvalService.OfferedTo(SignedIn.UserId);

    // Only its person's dismissal stops it everywhere.
    public Task<bool> DismissAlert(string alertId, [FromServices] AlertService alerts) =>
        alerts.DismissAsync(alertId, SignedIn.Account);

    // For a page that was not open when it began: above all the one the push brought up.
    public IReadOnlyList<AlertOfferedNotification> GetOfferedAlerts([FromServices] AlertService alerts) =>
        alerts.OfferedTo(SignedIn.Account);

    // A sees-all reader settles nothing in another's topic: reading is never deciding.
    private bool MayAnswerIn(TopicMetadata topic) =>
        topic.OwnerId is null
            ? Viewer.Sees(topic)
            : Viewer.Owns(topic)
              || topic.Shared && streamService.GetStreamState(topic.TopicId)?.CurrentSenderId == SignedIn.UserId;

    // Refused like the topic itself. Null when already answered, or asked where no topic holds yet.
    private async Task<TopicMetadata?> ApprovalTopicAsync(string approvalId) =>
        await TopicToAnswerInAsync(approvalService.TopicOfApproval(approvalId));

    private async Task<TopicMetadata?> TopicToAnswerInAsync(string? topicId)
    {
        if (topicId is null || !sessionService.TryGetSession(topicId, out var session) || session is null)
        {
            return null;
        }

        var topic = await threadStore.TopicOfAsync(session);
        RequireSees(topic);
        return topic;
    }

    // The model's own question, answered in the person's words: a choice's text or what they wrote. Its
    // asker's alone, as an approval is; false too once it is no longer pending. One acting for nobody
    // waits, unlike an approval, while no topic says whose it is: until one does, it is nobody's.
    public async Task<bool> AnswerQuestion(string questionId, string answer)
    {
        var topic = await QuestionTopicAsync(questionId);
        var mayAnswer = approvalService.AskerOfQuestion(questionId) is { } asker
            ? asker == SignedIn.Account
            : topic is not null && MayAnswerIn(topic);

        return mayAnswer
               && !string.IsNullOrWhiteSpace(answer)
               && await approvalService.AnswerQuestionAsync(questionId, answer.Trim());
    }

    // Every question the topic still waits on, for a page opening it or back on it: the whole truth
    // about its cards, since one answered or stopped while the page was away told it nothing.
    public async Task<IReadOnlyList<QuestionAskedMessage>> GetPendingQuestionsForTopic(string topicId)
    {
        return await SessionToReadAsync(topicId) is null ? [] : approvalService.PendingQuestionsForTopic(topicId);
    }

    // Every question waiting in a topic the caller may see in this space, on whichever page they are:
    // what marks a topic's row, asked as a page connects since one asked while it was away told it nothing.
    public async Task<IReadOnlyList<QuestionWaitingNotification>> GetWaitingQuestions()
    {
        var waiting = new List<QuestionWaitingNotification>();
        var seen = new Dictionary<string, bool>();
        foreach (var (topicId, held, asked) in approvalService.WaitingQuestions())
        {
            if (!seen.TryGetValue(topicId, out var sees))
            {
                var topic = sessionService.TryGetSession(topicId, out var session) && session is not null
                    ? await threadStore.TopicOfAsync(session)
                    : held;
                sees = seen[topicId] = topic is not null && topic.SpaceSlug == CurrentSpaceSlug
                                                         && topic.TenantId == SignedIn.Account.TenantId && Viewer.Sees(topic);
            }

            if (sees)
            {
                waiting.Add(new QuestionWaitingNotification(topicId, asked, CurrentSpaceSlug));
            }
        }

        return waiting;
    }

    // Refused like the topic itself. Null when already answered, or asked where no topic holds yet.
    private async Task<TopicMetadata?> QuestionTopicAsync(string questionId) =>
        await TopicToAnswerInAsync(approvalService.TopicOfQuestion(questionId));

    public async Task<bool> IsApprovalPending(string approvalId)
    {
        await ApprovalTopicAsync(approvalId);
        return approvalService.IsApprovalPending(approvalId);
    }

    // Every approval the topic still waits on, for a page opening it or back on it, as its questions are.
    public async Task<IReadOnlyList<ToolApprovalRequestMessage>> GetPendingApprovalsForTopic(string topicId)
    {
        return await SessionToReadAsync(topicId) is null ? [] : approvalService.PendingApprovalsForTopic(topicId);
    }

    // An installed page from before several could be told: the oldest, and the next when it asks again.
    public async Task<ToolApprovalRequestMessage?> GetPendingApprovalForTopic(string topicId)
    {
        return (await GetPendingApprovalsForTopic(topicId)).FirstOrDefault();
    }
}
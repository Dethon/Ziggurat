using Domain.DTOs;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

// Approvals and alerts asked of the person, and the push subscriptions that reach them off the page.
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

    // False is "not yours to answer" and it stays pending. One acting for nobody follows its topic's rule.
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

    // For a page that was not open when another channel asked.
    public IReadOnlyList<ToolApprovalRequestMessage> GetOfferedApprovals() =>
        approvalService.OfferedTo(SignedIn.UserId);

    // False is "not yours to dismiss" or already ended; only its person's dismissal stops it everywhere.
    public Task<bool> DismissAlert(string alertId, [FromServices] AlertService alerts) =>
        alerts.DismissAsync(alertId, SignedIn.Account);

    // For a page that was not open when it began: above all the one the push brought up.
    public IReadOnlyList<AlertOfferedNotification> GetOfferedAlerts([FromServices] AlertService alerts) =>
        alerts.OfferedTo(SignedIn.Account);

    // Reading is never deciding (sees-all settles nothing). Acting for nobody: the owner, in a shared topic
    // also whoever's turn is running, and in an unowned one whoever sees it.
    private bool MayAnswerIn(TopicMetadata topic) =>
        topic.OwnerId is null
            ? Viewer.Sees(topic)
            : Viewer.Owns(topic)
              || topic.Shared && streamService.GetStreamState(topic.TopicId)?.CurrentSenderId == SignedIn.UserId;

    // Refused like the topic itself. Null when already answered, or asked where no topic holds yet.
    private async Task<TopicMetadata?> ApprovalTopicAsync(string approvalId)
    {
        if (approvalService.TopicOfApproval(approvalId) is not { } topicId
            || !sessionService.TryGetSession(topicId, out var session) || session is null)
        {
            return null;
        }

        var topic = await threadStore.TopicOfAsync(session);
        RequireSees(topic);
        return topic;
    }

    public async Task<bool> IsApprovalPending(string approvalId)
    {
        await ApprovalTopicAsync(approvalId);
        return approvalService.IsApprovalPending(approvalId);
    }

    public async Task<ToolApprovalRequestMessage?> GetPendingApprovalForTopic(string topicId)
    {
        await SessionToReadAsync(topicId);
        return approvalService.GetPendingApprovalForTopic(topicId);
    }
}
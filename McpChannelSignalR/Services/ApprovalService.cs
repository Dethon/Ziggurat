using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

// What this server asks a person and waits on:
//   ApprovalService.cs            a tool call's approval, asked in a topic or offered to its asker
//   ApprovalService.Questions.cs  the model's own question for the turn's person
public sealed partial class ApprovalService(
    StreamService streamService,
    SessionService sessionService,
    IThreadStateStore threadStore,
    IHubNotificationSender hubNotificationSender,
    IPushNotificationService pushNotifications,
    AccountConnections connections,
    ILogger<ApprovalService> logger) : IApprovalService
{
    private readonly ConcurrentDictionary<string, ApprovalContext> _pendingApprovals = new();
    private long _approvalsAsked;

    public async Task<string> RequestApprovalAsync(
        RequestApprovalParams p, Account? asker = null, CancellationToken ct = default)
    {
        // A question nobody can see must not hold the turn (ADR-0035). With no live session the
        // prompt renders to nobody, and a registration under the unresolved spelling could never
        // be answered — not even deleting the topic released it. It is no answer at once, so the
        // run continues — or, when its asker is offered it elsewhere, waits on them there.
        var topicId = sessionService.GetTopicIdByConversationId(p.ConversationId);
        if (topicId is null)
        {
            logger.LogDebug(
                "RequestApproval: no live session for conversation {ConversationId}; not asked here",
                p.ConversationId);
            return ChannelProtocol.NoAnswer;
        }

        var requests = p.Requests;
        var approvalId = OwnIdOf(p.ApprovalId);

        var context = new ApprovalContext
        {
            TopicId = topicId,
            Requests = requests,
            Asker = asker,
            Order = Interlocked.Increment(ref _approvalsAsked)
        };

        _pendingApprovals[approvalId] = context;

        try
        {
            var request = new ToolApprovalRequestMessage(approvalId, requests, asker?.UserId);
            var isOnTheStream = await streamService.WriteMessageAsync(topicId, new ChatStreamMessage { ApprovalRequest = request });
            if (sessionService.GetSessionByConversationId(p.ConversationId) is { } session)
            {
                if (!isOnTheStream)
                {
                    await TellAskedAsync(session, topicId, request);
                }

                if (asker is not null)
                {
                    _ = PushAskedAsync(asker, session, topicId, requests, approvalId);
                }
            }

            // What was let through, or turned down, the topic already shows: the call streamed as the model
            // wrote it, and its answer (or the refusal the turn ends on) follows as its result.
            var (result, _) = await WaitAsync(approvalId, context, ct);

            return result.ToString().ToLowerInvariant();
        }
        finally
        {
            _pendingApprovals.TryRemove(approvalId, out _);
            context.Dispose();
        }
    }

    // The question another channel asked, offered to its asker on every chat client they have open,
    // wherever they are — or, with none open, on their devices, waiting for them to open one. It
    // needs no live session: it is put to a person, not to a topic. Sent to the asker's account group
    // alone: whoever sees all is never offered another person's question.
    public async Task<string> OfferApprovalAsync(OfferApprovalParams p, CancellationToken ct = default)
    {
        var approvalId = OwnIdOf(p.ApprovalId);
        var session = sessionService.GetSessionByConversationId(p.ConversationId);
        var context = new ApprovalContext
        {
            TopicId = sessionService.GetTopicIdByConversationId(p.ConversationId),
            SpaceSlug = session?.SpaceSlug,
            Requests = p.Requests,
            Asker = p.Asker,
            Offered = true,
            Order = Interlocked.Increment(ref _approvalsAsked)
        };

        if (!_pendingApprovals.TryAdd(approvalId, context))
        {
            // Already showing here, asked in a topic: one card is enough.
            return ChannelProtocol.NoAnswer;
        }

        try
        {
            var request = new ToolApprovalRequestMessage(approvalId, p.Requests, p.Asker.UserId);
            await hubNotificationSender.SendToGroupAsync(
                TopicAudience.Account(p.Asker.UserId), "OnApprovalOffered",
                new ApprovalOfferedNotification(request, context.TopicId), CancellationToken.None);
            if (!connections.AnyOpen(p.Asker.UserId))
            {
                await PushOfferAsync(p, context.SpaceSlug ?? SpaceConfig.DefaultSlug);
            }

            var (result, elsewhere) = await WaitAsync(approvalId, context, ct);
            return elsewhere ? ChannelProtocol.NoAnswer : result.ToString().ToLowerInvariant();
        }
        finally
        {
            _pendingApprovals.TryRemove(approvalId, out _);
            context.Dispose();
        }
    }

    // Called off — the turn stopped, or the question was answered elsewhere before a settle could
    // name it here — the card is taken down as an answer would take it down.
    private async Task<(ToolApprovalResult Result, bool Elsewhere)> WaitAsync(
        string approvalId, ApprovalContext context, CancellationToken ct)
    {
        try
        {
            return await context.WaitForApprovalAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (_pendingApprovals.TryRemove(approvalId, out _))
            {
                await NotifyResolvedAsync(context, approvalId, answeredElsewhere: false);
            }

            throw;
        }
    }

    // The question's own id when the agent named one, so it can be settled by it; a whole GUID
    // either way, since the id is all a browser sends to answer it.
    private static string OwnIdOf(string? approvalId) =>
        approvalId is not null && Guid.TryParseExact(approvalId, "N", out _)
            ? approvalId
            : Guid.NewGuid().ToString("N");

    // The card with no stream to come on, to whoever would have read it there and nobody else.
    private async Task TellAskedAsync(ChannelSession session, string topicId, ToolApprovalRequestMessage request)
    {
        try
        {
            var spaceSlug = session.SpaceSlug ?? SpaceConfig.DefaultSlug;
            await hubNotificationSender.SendToTopicAsync(
                await threadStore.TopicOfAsync(session), spaceSlug, "OnApprovalAsked",
                new ApprovalAskedNotification(topicId, request, spaceSlug));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to tell topic {TopicId} of approval {ApprovalId}", topicId, request.ApprovalId);
        }
    }

    // The card renders on a page its asker may not be looking at — the app in their pocket — so their
    // devices are told, as a finished reply's are, and a tap opens the conversation holding it. The
    // worker stays quiet where the space is on screen and the card already shows.
    private async Task PushAskedAsync(
        Account asker, ChannelSession session, string topicId, IReadOnlyList<ToolApprovalRequest> requests, string approvalId)
    {
        try
        {
            var spaceSlug = session.SpaceSlug ?? SpaceConfig.DefaultSlug;
            var question = $"Approve {ToolNames(requests)}?";
            await pushNotifications.SendToPersonAsync(asker, spaceSlug, new PushNotice(
                "Approval needed",
                session.TopicName is { Length: > 0 } name ? $"{question} ({name})" : question,
                $"/{spaceSlug}",
                PushTopic.Of(session.AgentId, topicId, await threadStore.TopicOfAsync(session))));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to push approval {ApprovalId} to its asker's devices", approvalId);
        }
    }

    private static string ToolNames(IReadOnlyList<ToolApprovalRequest> requests) =>
        string.Join(", ", requests.Select(r => r.ToolName.Split("__").Last()));

    private async Task PushOfferAsync(OfferApprovalParams p, string spaceSlug)
    {
        try
        {
            await pushNotifications.SendToPersonAsync(
                p.Asker, spaceSlug, new PushNotice("Approval needed", $"Approve {ToolNames(p.Requests)}?", "/"));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to push approval {ApprovalId} to its asker's devices", p.ApprovalId);
        }
    }

    // Answered on another of the asker's channels. A question asked here still lets through what it
    // asked about, as if answered on the card; every browser showing it is told who answered it.
    public async Task SettleApprovalAsync(string approvalId, ToolApprovalResult result)
    {
        if (!_pendingApprovals.TryRemove(approvalId, out var context))
        {
            return;
        }

        // Its asker's waiver let it through: nobody answered it anywhere.
        await NotifyResolvedAsync(context, approvalId, answeredElsewhere: result is not ToolApprovalResult.AutoApproved);
        await TellWaivedAsync(context, result);
        context.TrySetResult(result, elsewhere: true);
    }

    public async Task RespondToApprovalAsync(string approvalId, string result)
    {
        if (!_pendingApprovals.TryRemove(approvalId, out var context))
        {
            logger.LogWarning("RespondToApproval: approvalId {ApprovalId} not found or already processed", approvalId);
            return;
        }

        var approvalResult = Enum.Parse<ToolApprovalResult>(result, ignoreCase: true);

        await NotifyResolvedAsync(context, approvalId, answeredElsewhere: false);
        await TellWaivedAsync(context, approvalResult);

        context.TrySetResult(approvalResult);
    }

    // The agent keeps the waiver once it has the answer; the asker's pages are told of it here, with the card.
    private async Task TellWaivedAsync(ApprovalContext context, ToolApprovalResult result)
    {
        if (result is ToolApprovalResult.ApprovedForConversation && context is { TopicId: { } topicId, Asker: { } asker })
        {
            await hubNotificationSender.SendToGroupAsync(
                TopicAudience.Account(asker.UserId), "OnApprovalsWaived", new ApprovalsWaivedNotification(topicId, Waived: true));
        }
    }

    // Taking the prompt off every browser showing it is the whole of this push, so it goes to the
    // browsers that may see the topic and no others — or, for a question offered to a person, to
    // that person's. The call itself, and its answer, stream with the reply as every call does.
    private async Task NotifyResolvedAsync(ApprovalContext context, string approvalId, bool answeredElsewhere)
    {
        if (context is { Offered: true, Asker: { } asker })
        {
            await hubNotificationSender.SendToGroupAsync(
                TopicAudience.Account(asker.UserId), "OnApprovalResolved",
                new ApprovalResolvedNotification("", approvalId, AnsweredElsewhere: answeredElsewhere));
            return;
        }

        if (context.TopicId is { } topicId)
        {
            await TellTopicAsync(
                topicId, "OnApprovalResolved",
                spaceSlug => new ApprovalResolvedNotification(
                    topicId, approvalId, SpaceSlug: spaceSlug, AnsweredElsewhere: answeredElsewhere));
        }
    }

    // To the browsers that may see the topic and no others; to every browser once no session says
    // which space it is in (a deleted topic's ended with it).
    private async Task TellTopicAsync(string topicId, string method, Func<string?, object> notificationFor)
    {
        sessionService.TryGetSession(topicId, out var session);

        try
        {
            var notification = notificationFor(session?.SpaceSlug);
            if (session?.SpaceSlug is not { } spaceSlug)
            {
                await hubNotificationSender.SendAsync(method, notification);
                return;
            }

            var topic = await threadStore.TopicOfAsync(session);
            await hubNotificationSender.SendToTopicAsync(topic, spaceSlug, method, notification);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to tell topic {TopicId} of {Method}", topicId, method);
        }
    }

    // Which topic a pending approval was asked in, so whoever answers it can be held to that
    // topic's visibility. Null once it is answered, when it never was asked, and for a question
    // offered to a person rather than asked in a topic.
    public string? TopicOfApproval(string approvalId) =>
        _pendingApprovals.TryGetValue(approvalId, out var context) && !context.Offered ? context.TopicId : null;

    // Whose question a pending approval is: the one account that may answer it. Null for a question
    // acting for nobody, which its topic's own rule answers.
    public Account? AskerOf(string approvalId) =>
        _pendingApprovals.TryGetValue(approvalId, out var context) ? context.Asker : null;

    // The questions offered to one person, for a chat client catching up on what it missed while it
    // was not open.
    public IReadOnlyList<ToolApprovalRequestMessage> OfferedTo(string userId) =>
        [.. _pendingApprovals
            .Where(kv => kv.Value is { Offered: true, Asker: { } asker } && asker.UserId == userId)
            .OrderBy(kv => kv.Value.Order)
            .Select(kv => new ToolApprovalRequestMessage(kv.Key, kv.Value.Requests, userId))];

    public bool IsApprovalPending(string approvalId)
    {
        return _pendingApprovals.ContainsKey(approvalId);
    }

    // Every approval a topic still waits on, oldest first: tool calls run side by side, so a page joining
    // it, or back on it, may find several.
    public IReadOnlyList<ToolApprovalRequestMessage> PendingApprovalsForTopic(string topicId) =>
        [.. _pendingApprovals
            .Where(kv => !kv.Value.Offered && kv.Value.TopicId == topicId)
            .OrderBy(kv => kv.Value.Order)
            .Select(kv => new ToolApprovalRequestMessage(kv.Key, kv.Value.Requests, kv.Value.Asker?.UserId))];

    // The topic is over — deleted, or stopped with no agent to tell — so every prompt it raised is
    // over with it. The waiting tool call is told no, and the browsers showing the prompt are told the
    // same way an answer tells them: left up, the modal asks about a turn that no longer exists. The
    // model's own questions go with them, answered by nobody.
    public Task CancelPendingForTopicAsync(string topicId) => EndForTopicAsync(topicId, answered: true);

    // Stopped, and its agent told: the prompts come down and nothing is answered. The agent's cancel
    // ends the turn and its waiting calls with it, so the turn is kept as stopped whenever that cancel
    // arrives. An answer given here raced it: reaching the agent first, it ended the turn on a call the
    // person never turned down, or sent the model on to say nobody answered, with nothing to carry on.
    public Task CallOffForTopicAsync(string topicId) => EndForTopicAsync(topicId, answered: false);

    private async Task EndForTopicAsync(string topicId, bool answered)
    {
        var expiredApprovals = _pendingApprovals
            .Where(kv => !kv.Value.Offered && kv.Value.TopicId == topicId)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var approvalId in expiredApprovals)
        {
            if (!_pendingApprovals.TryRemove(approvalId, out var context))
            {
                continue;
            }

            await NotifyResolvedAsync(context, approvalId, answeredElsewhere: false);

            if (answered)
            {
                context.TrySetResult(ToolApprovalResult.Rejected);
            }
        }

        await EndQuestionsOfTopicAsync(topicId, answered);
    }
}
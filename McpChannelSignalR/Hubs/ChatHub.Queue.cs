using System.Diagnostics;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.SignalR;

namespace McpChannelSignalR.Hubs;

// The topic's queue behind a running reply: enqueue, withdraw, steer, stop, and the words handed back
// (chat-queue.md).
public sealed partial class ChatHub
{
    // Sent once the running turn ends (QueueDispatcher). False when nothing runs to queue behind: the
    // page's signal to open a stream itself. A refusal is a HubException, never a stream end.
    public async Task<bool> EnqueueMessage(
        string topicId,
        string message,
        string? correlationId,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference>? attachments = null)
    {
        if (await SessionToContinueAsync(topicId) is not { } session)
        {
            return false;
        }

        if (streamService.Hold(topicId) is not { } stream)
        {
            return false;
        }

        var turn = new TurnMessage(message, correlationId, configPatch, attachments);
        var (queued, refusal) = await QueueAsync(session, SenderOf(topicId, session), turn, stream, Context.ConnectionAborted);
        return refusal is null ? queued : throw new HubException(refusal);
    }

    // With its revision, as pushed: a page catching up keeps whichever was read later.
    public async Task<QueueChangedNotification> GetQueue(string topicId)
    {
        var session = await SessionToReadAsync(topicId);
        return streamService.QueueOf(topicId)
            .ToNotification(topicId, session?.SpaceSlug ?? SpaceConfig.DefaultSlug);
    }

    // Also deletes its files nothing else names (the conversation, the queue), and only this
    // conversation's: nothing checked the ids a page queued. Unreadable just now, they are left to the sweep.
    public async Task RemoveQueued(string topicId, string queuedId)
    {
        var withdrawal = await WithdrawAsync(topicId, queuedId);
        var removed = withdrawal.Message;
        var conversationId = removed.Sender.Conversation.ConversationId;
        ConversationHistory conversation;
        try
        {
            conversation = await threadStore.GetConversationAsync(
                new AgentKey(conversationId, removed.Sender.AgentId).ToString());
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read conversation {ConversationId} to delete a removed message's files", conversationId);
            return;
        }

        attachmentService.Delete((removed.Message.Attachments ?? [])
            .Select(a => a.Id)
            .Where(id => attachmentService.ConversationOf(id)?.ConversationId == conversationId)
            .Except(conversation.HeldAttachments())
            .Except(withdrawal.StillQueuedAttachments()));
    }

    // Into the sender's composer; its files are kept, since the composer holds them now.
    public async Task<ReturnedMessage> TakeBackQueued(string topicId, string queuedId) =>
        (await WithdrawAsync(topicId, queuedId)).Message.ToReturned();

    // The caller's queued message into their own running turn, at its next tool boundary. Vouched for
    // afresh for the session that queued it (a device signed out meanwhile sends nothing; it keeps its
    // place), then taken and sent in agent order. Written on the stream at the turn's end (StartSteers).
    public async Task SteerQueued(string topicId, string queuedId)
    {
        await SessionToReadAsync(topicId);
        var queued = streamService.QueueOf(topicId).Messages
            .FirstOrDefault(m => m.Id == queuedId && m.Sender.Principal.Account == SignedIn.Account);
        var vouching = queued is null
            ? null
            : await turns.VouchingAsync(queued.Sender.UserId, queued.Sender.SessionId, Context.ConnectionAborted);
        if (vouching is NotVouched unvouched)
        {
            throw new HubException(unvouched.Refusal);
        }

        var outcome = await streamService.InAgentOrderAsync(async () =>
        {
            var steering = streamService.Steer(topicId, queuedId, SignedIn.Account);
            if (steering is not Steered { Message: var steer })
            {
                return steering;
            }

            // Unvouched only if it was not queued as the caller's a moment ago: it had left the queue, so it was sent.
            if (vouching is not Vouched { Account: var vouched })
            {
                streamService.Unsteer(topicId, steer);
                return new SteerRefused(TopicRefusals.AlreadySent);
            }

            if (!await turns.SteerAsync(new VouchedSender(steer.Sender, vouched), steer, CancellationToken.None))
            {
                streamService.Unsteer(topicId, steer);
                return new SteerRefused(TopicRefusals.NotLive);
            }

            streamService.SteerHeard(topicId, steer);
            return steering;
        });
        switch (outcome)
        {
            case SteerRefused refused:
                // One put back may have been told as steering meanwhile.
                if (queued is not null)
                {
                    await queueNews.TellOrLogAsync(queued.Sender);
                }

                throw new HubException(refused.Refusal);
            case Steered steered:
                await queueNews.TellOrLogAsync(steered.Message.Sender);
                break;
        }
    }

    // Visibility is checked before anything is taken, so a refusal leaves the words held, not lost.
    public async Task<IReadOnlyList<ReturnedMessage>> TakeReturned(string topicId)
    {
        await SessionToReadAsync(topicId);
        return [.. streamService.TakeReturned(topicId, SignedIn.Account).Select(m => m.ToReturned())];
    }

    // Asked by person, not topic: the unshared topic is no longer one they may take them from.
    public IReadOnlyList<ReturnedMessage> TakeUnshared() =>
        [.. streamService.TakeUnshared(SignedIn.Account).Select(m => m.ToReturned())];

    private async Task<Withdrawn> WithdrawAsync(string topicId, string queuedId)
    {
        await SessionToReadAsync(topicId);
        var withdrawn = streamService.Withdraw(topicId, queuedId, SignedIn.Account) switch
        {
            Withdrawn taken => taken,
            WithdrawalRefused refused => throw new HubException(refused.Refusal),
            _ => throw new UnreachableException()
        };
        await queueNews.TellOrLogAsync(withdrawn.Message.Sender);
        return withdrawn;
    }

    // Admitted as a send is before it waits (and vouched for again as it leaves). The held place on the
    // stream is given up either way: by queueing, or, refused, by Release. A stop meanwhile hands it back.
    private async Task<(bool Queued, string? Refusal)> QueueAsync(
        ChannelSession session, SenderSnapshot sender, TurnMessage turn, StreamKey stream, CancellationToken ct)
    {
        string? refusal;
        try
        {
            refusal = await AdmissionRefusalAsync(session, turn.ConfigPatch, turn.Attachments, ct);
            if (refusal is null && await turns.VouchingAsync(sender.UserId, sender.SessionId, ct) is NotVouched unvouched)
            {
                refusal = unvouched.Refusal;
            }
        }
        catch
        {
            streamService.Release(stream);
            throw;
        }

        if (refusal is not null)
        {
            streamService.Release(stream);
            return (false, refusal);
        }

        switch (streamService.Enqueue(stream, sender, turn))
        {
            case Queueing.NotRunning:
                return (false, null);
            case Queueing.Returned:
                await queueNews.TellReturnedOrLogAsync([(sender, turn.CorrelationId)]);
                return (true, null);
            case Queueing.Unshared:
                await queueNews.TellUnsharedOrLogAsync([(sender, turn.CorrelationId)]);
                return (true, null);
            default:
                await queueNews.TellAsync(sender);
                return (true, null);
        }
    }

    public async Task CancelTopic(string topicId)
    {
        var session = await SessionToContinueAsync(topicId);

        // Starting the next queued one instead would race the agent's teardown, which drops whatever
        // arrives behind a cancel.
        var returned = await streamService.StopAsync(topicId, async handedBack =>
        {
            logger.LogDebug("Stopping topic {TopicId} of conversation {ConversationId}: {Count} handed back",
                topicId, session?.Identity.ConversationId ?? "(no session: the agent is not told)", handedBack.Count);
            if (session is not null)
            {
                await notificationEmitter.EmitCancelAsync(new ChannelCancelNotification
                {
                    ConversationId = session.Identity.ConversationId,
                    AgentId = session.AgentId,
                    Timestamp = DateTimeOffset.UtcNow,
                    ReturnedTurnKeys = [.. handedBack.Select(m => m.Id)]
                });
            }
        });
        if (returned.Count > 0)
        {
            await queueNews.TellOrLogAsync(returned[0].Sender);
            await queueNews.TellReturnedOrLogAsync(returned.Select(m => (m.Sender, m.Message.CorrelationId)));
        }

        // Left pending, it holds the tool call open and the modal on screen over an ended stream.
        await approvalService.CancelPendingApprovalsForTopicAsync(topicId);
    }
}
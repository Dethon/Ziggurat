using System.Runtime.CompilerServices;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using McpChannelSignalR.Internal;
using McpChannelSignalR.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;

namespace McpChannelSignalR.Hubs;

// Sending a turn and following its stream, or resuming one.
public sealed partial class ChatHub
{
    public async Task<bool> IsProcessing(string topicId)
    {
        await SessionToReadAsync(topicId);
        return streamService.IsStreaming(topicId);
    }

    public async Task<StreamState?> GetStreamState(string topicId)
    {
        await SessionToReadAsync(topicId);
        return streamService.GetStreamState(topicId);
    }

    // For installed pages from before StreamSeen.
    public IAsyncEnumerable<ChatStreamMessage> ResumeStream(
        string topicId,
        CancellationToken cancellationToken) =>
        ResumeStreamFrom(topicId, null, cancellationToken);

    // The page says how much of the stream it drew; everything carried since is handed over first, taken
    // with the subscription (StreamService.Join), so nothing written between the two is lost.
    public async IAsyncEnumerable<ChatStreamMessage> ResumeStreamFrom(
        string topicId,
        StreamSeen? seen,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await SessionToReadAsync(topicId);
        var state = streamService.GetStreamState(topicId);
        if (state is null || !state.IsProcessing)
        {
            yield break;
        }

        if (streamService.Join(topicId, seen) is not var (liveStream, carried))
        {
            yield break;
        }

        // A page from before StreamSeen gets the people's messages alone: it cannot tell a message's rest
        // from its whole.
        foreach (var earlier in carried.Where(m => seen is not null ? m.ApprovalRequest is null : m.UserMessage is not null))
        {
            yield return earlier;
        }

        var pendingApproval = approvalService.GetPendingApprovalForTopic(topicId);
        if (pendingApproval is not null)
        {
            yield return new ChatStreamMessage { ApprovalRequest = pendingApproval };
        }

        await foreach (var msg in WhileTheyMaySee(topicId, liveStream.ReadAllAsync(cancellationToken))
                           .IgnoreCancellation(cancellationToken))
        {
            yield return msg;
        }
    }

    // A reply streams only while the page's person may see the topic (made private mid-reply), re-asked
    // only when the audience changed (StreamService.AudienceOf).
    private async IAsyncEnumerable<ChatStreamMessage> WhileTheyMaySee(
        string topicId, IAsyncEnumerable<ChatStreamMessage> chunks)
    {
        var seen = streamService.AudienceOf(topicId);
        await foreach (var chunk in chunks)
        {
            if (streamService.AudienceOf(topicId) is var now && now != seen)
            {
                seen = now;
                if (!sessionService.TryGetSession(topicId, out var session) || session is null
                    || await threadStore.TopicOfAsync(session) is not { } topic || !Viewer.Sees(topic))
                {
                    yield break;
                }
            }

            yield return chunk;
        }
    }

    public IAsyncEnumerable<ChatStreamMessage> SendMessage(
        string topicId,
        string message,
        string? correlationId,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference>? attachments,
        CancellationToken cancellationToken) =>
        SendTurn(topicId, message, correlationId, configPatch, attachments, rerunOf: null, cancellationToken);

    // A reroll: the message the line already ends on (rerunOf, its entry id), sent again as itself so the
    // agent answers it again rather than hearing it twice. Its own method: installed pages bind SendMessage.
    public IAsyncEnumerable<ChatStreamMessage> SendRerun(
        string topicId,
        string message,
        string? correlationId,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference>? attachments,
        string rerunOf,
        CancellationToken cancellationToken) =>
        SendTurn(topicId, message, correlationId, configPatch, attachments, rerunOf, cancellationToken);

    // The model carries on a cut-off reply (stopped, or out of room) on a hidden ask (Continuation).
    public async IAsyncEnumerable<ChatStreamMessage> SendContinue(
        string topicId,
        string? correlationId,
        AgentConfigPatch? configPatch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (await SessionToContinueAsync(topicId) is { } session)
        {
            var messages = await threadStore.GetMessagesAsync(new AgentKey(session.Identity.ConversationId, session.AgentId).ToString()) ?? [];
            // Past any Continue's ask (a continuation stopped before it said anything).
            var lastReply = messages.Reverse().TakeWhile(m => !Transcript.StartsPersonsTurn(m))
                .FirstOrDefault(m => m.Role == ChatRole.Assistant && !string.IsNullOrEmpty(m.Text));
            if (lastReply?.IsInterrupted() != true)
            {
                throw new HubException(TopicRefusals.NothingToContinue);
            }
        }

        await foreach (var chunk in SendTurn(
                           topicId, Continuation.Instruction, correlationId, configPatch, null, rerunOf: null, cancellationToken,
                           continuation: true))
        {
            yield return chunk;
        }
    }

    private async IAsyncEnumerable<ChatStreamMessage> SendTurn(
        string topicId,
        string message,
        string? correlationId,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference>? attachments,
        string? rerunOf,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        bool continuation = false)
    {
        if (await SessionToContinueAsync(topicId) is not { } session)
        {
            yield return new ChatStreamMessage
            {
                Error = "Session not found. Please start a session first.",
                IsComplete = true
            };
            yield break;
        }

        var userId = SignedIn.UserId;
        var conversationId = session.Identity.ConversationId;

        // The prompt is what a joining page draws as the person's message; Continue's ask is none.
        var (broadcastChannel, linkedToken, opened, stream) =
            streamService.OpenOrHold(topicId, continuation ? "" : message, userId, SignedIn.Account, cancellationToken);

        // Subscribe before emitting so no early reply chunks are lost.
        var (subscription, carried) = streamService.Join(topicId, broadcastChannel);

        // A page that had not heard the stream start must not jump the queue: the message queues, and the
        // wire follows the stream, which carries it once its turn starts.
        if (!opened && rerunOf is null && !continuation)
        {
            var (_, refusal) = await QueueAsync(
                session, SenderOf(topicId, session), new TurnMessage(message, correlationId, configPatch, attachments),
                stream, cancellationToken);
            if (refusal is not null)
            {
                yield return new ChatStreamMessage { Error = refusal, RefusedSend = true };
            }

            await foreach (var chunk in FollowAsync(topicId, carried, subscription, linkedToken, cancellationToken))
            {
                yield return chunk;
            }

            yield break;
        }

        // Refused before anything is written or emitted, on the stream-error path an undeliverable message
        // uses, so every browser sees the same end.
        if (await AdmissionRefusalAsync(session, configPatch, attachments, cancellationToken) is { } refused)
        {
            await AnswerRefusedAsync(topicId, conversationId, refused);
            await foreach (var refusalChunk in
                subscription.ReadAllAsync(linkedToken).IgnoreCancellation(cancellationToken))
            {
                yield return refusalChunk;
            }

            yield break;
        }

        // An unvouched turn is refused here too: the agent would refuse it only after the page showed it sent.
        var sender = SenderOf(topicId, session);
        var turn = new TurnMessage(message, correlationId, configPatch, attachments, rerunOf, continuation);
        if (await turns.VouchAsync(sender, cancellationToken) is not { } vouched)
        {
            await ForgetIfNeverUsedAsync(session.AgentId, session.Identity.ChatId, topicId);
            await foreach (var unvouchedChunk in
                subscription.ReadAllAsync(linkedToken).IgnoreCancellation(cancellationToken))
            {
                yield return unvouchedChunk;
            }

            yield break;
        }

        // A stop during vouching hands the message back (StartSendAsync).
        var started = await streamService.StartSendAsync(stream, sender, turn, async () =>
        {
            await turns.WriteMessageAsync(sender, turn);
            await turns.EmitAsync(vouched, turn, cancellationToken);
        });
        if (started != SendStart.Started)
        {
            if (started == SendStart.Returned)
            {
                await queueNews.TellReturnedOrLogAsync([(sender, turn.CorrelationId)]);
            }

            yield break;
        }

        // The topic's other pages follow a stream they are told started; told only once it has, since a
        // stop may have taken it back. A queued message needs no telling: it rides the stream.
        await hubSender.TellTurnStartedAsync(
            threadStore, await threadStore.TopicOfAsync(session), topicId, sender.SpaceSlug);

        await foreach (var chunk in FollowAsync(topicId, carried, subscription, linkedToken, cancellationToken))
        {
            yield return chunk;
        }
    }

    // Ends when the channel completes (nothing pending or queued), never on an IsComplete message.
    private async IAsyncEnumerable<ChatStreamMessage> FollowAsync(
        string topicId,
        IReadOnlyList<ChatStreamMessage> carried,
        System.Threading.Channels.ChannelReader<ChatStreamMessage> subscription,
        CancellationToken linkedToken,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // An approval it carried is the other person's, shown to them where it was asked.
        foreach (var earlier in carried.Where(m => m.ApprovalRequest is null))
        {
            yield return earlier;
        }

        // The stream's token is its opener's; a wire that joined it ends with its own caller too.
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(linkedToken, cancellationToken);
        await foreach (var msg in WhileTheyMaySee(topicId, subscription.ReadAllAsync(reading.Token))
                           .IgnoreCancellation(cancellationToken))
        {
            yield return msg;
        }
    }

    private async Task AnswerRefusedAsync(string topicId, string conversationId, string refusal)
    {
        logger.LogInformation(
            "Refusing a message with attachments for conversation {ConversationId} (topic {TopicId}): {Reason}",
            conversationId, topicId, refusal);

        await streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = conversationId,
            Content = refusal,
            ContentType = ReplyContentType.Error,
            IsComplete = true
        });
    }

    // A refused first message leaves a conversation that never held one: forgotten, not listed empty.
    // Nobody else is told, since nothing was ever said there.
    private async Task ForgetIfNeverUsedAsync(string agentId, long chatId, string topicId)
    {
        if (await threadStore.GetTopicAsync(SignedIn.TenantId, agentId, chatId, topicId) is { MessageCount: 0 })
        {
            await threadStore.DeleteTopicAsync(SignedIn.TenantId, agentId, chatId, topicId);
        }
    }
}
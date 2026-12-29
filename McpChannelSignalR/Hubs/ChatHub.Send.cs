using System.Diagnostics;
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

public sealed partial class ChatHub
{
    public async Task<bool> IsProcessing(string topicId)
    {
        await SessionToReadAsync(topicId);
        return streamService.IsStreaming(topicId);
    }

    public async Task<StreamState?> GetStreamState(string topicId)
    {
        await AsSharedNowAsync(topicId, SessionToReadAsync);
        return streamService.GetStreamState(topicId);
    }

    // For installed pages from before StreamSeen.
    public IAsyncEnumerable<ChatStreamMessage> ResumeStream(
        string topicId,
        CancellationToken cancellationToken) =>
        ResumeStreamFrom(topicId, null, cancellationToken);

    public async IAsyncEnumerable<ChatStreamMessage> ResumeStreamFrom(
        string topicId,
        StreamSeen? seen,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var audience = streamService.AudienceOf(topicId);
        await SessionToReadAsync(topicId);
        await foreach (var msg in WhileTheyMaySee(topicId, audience, RestOfTheReply(topicId, seen, cancellationToken))
                           .IgnoreCancellation(cancellationToken))
        {
            yield return msg;
        }
    }

    private async IAsyncEnumerable<ChatStreamMessage> RestOfTheReply(
        string topicId, StreamSeen? seen, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (streamService.Join(topicId, seen) is not var (liveStream, carried))
        {
            foreach (var rest in seen is null ? [] : streamService.RestOf(topicId, seen).Where(m => m.ApprovalRequest is null))
            {
                yield return rest;
            }

            yield break;
        }

        // A page from before StreamSeen gets people's messages alone: it cannot tell a message's rest from its whole.
        foreach (var earlier in carried.Where(m => seen is not null ? m.ApprovalRequest is null : m.UserMessage is not null))
        {
            yield return earlier;
        }

        foreach (var approval in approvalService.PendingApprovalsForTopic(topicId))
        {
            yield return new ChatStreamMessage { ApprovalRequest = approval };
        }

        foreach (var question in approvalService.PendingQuestionsForTopic(topicId))
        {
            yield return streamService.AsQuestionChunk(topicId, question);
        }

        await foreach (var msg in liveStream.ReadAllAsync(cancellationToken))
        {
            yield return msg;
        }
    }

    // `seen`: the topic's audience as it was before the caller's right to see it was asked. Read any later, an
    // unshare made while that was being answered passes for the audience they were let in with.
    private async IAsyncEnumerable<ChatStreamMessage> WhileTheyMaySee(
        string topicId, int seen, IAsyncEnumerable<ChatStreamMessage> chunks)
    {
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

    // A person's turn of any kind, answered with what became of it. Its reply is no part of the answer: every page,
    // the sender's too, follows it by ResumeStreamFrom.
    //
    // As a stream of one answer: the hub takes a page's ordinary calls one at a time, and this one waits on the
    // accounts service while the person may press Stop.
    public async IAsyncEnumerable<SendReceipt> SendTurn(TurnRequest request)
    {
        // Before anything is waited for, so a Stop that passes it is known to have come after it.
        var sentBehind = streamService.RunningNow(request.TopicId);
        yield return await recentSends.OnceAsync(SignedIn.Account, request.SentAs, () => AnswerAsync(request, sentBehind));
    }

    private async Task<SendReceipt> AnswerAsync(TurnRequest request, StreamKey? sentBehind)
    {
        try
        {
            if (await AsSharedNowAsync(request.TopicId, SessionToSendInAsync) is not { } session)
            {
                return SendReceipt.Refused(NoSuchConversation);
            }

            if (request.Continuation)
            {
                await RequireSomethingToContinueAsync(session);
            }

            return await TakeAsync(
                session,
                streamService.OpenOrHold(request.TopicId, SignedIn.Account, sentBehind),
                new TurnMessage(
                    request.Continuation ? Continuation.Instruction : request.Message, request.SentAs, request.ConfigPatch,
                    request.Attachments, request.RerunOf, request.Continuation, request.Spoken, request.RetryOf));
        }
        catch (HubException refused)
        {
            return SendReceipt.Refused(refused.Message);
        }
    }

    // What becomes of a turn whose place on the topic's stream is held: started where it opened the stream, queued
    // behind the turn running there, or refused, which nobody but its sender hears of. Not bound to the page that
    // sent it, which may close or lose its connection meanwhile.
    private async Task<SendReceipt> TakeAsync(ChannelSession session, HeldPlace place, TurnMessage turn)
    {
        var stream = place.Stream;
        var sender = SenderOf(stream.TopicId, session);
        Vouching vouching;
        try
        {
            vouching = AdmissionRefusal(session, place, turn) is { } inadmissible
                ? new NotVouched(inadmissible)
                : await turns.VouchingAsync(sender.UserId, sender.SessionId, CancellationToken.None);
            if (vouching is Vouched)
            {
                turn = turn with { SideChat = await MainChatsNewsAsync(session, turn) };
            }
        }
        catch
        {
            streamService.Release(stream);
            throw;
        }

        return vouching switch
        {
            Vouched vouched when place.Opened => await StartAsync(stream, new VouchedSender(sender, vouched.Account), turn),
            Vouched => await QueueAsync(stream, sender, turn),
            NotVouched refused => await RefuseAsync(stream, sender, refused.Refusal),
            _ => throw new UnreachableException()
        };
    }

    private async Task<SendReceipt> StartAsync(StreamKey stream, VouchedSender vouched, TurnMessage turn)
    {
        var sender = vouched.Sender;
        switch (await streamService.StartSendAsync(stream, sender, turn, () => turns.SendIfHeard(vouched, turn)))
        {
            case SendStart.Unheard:
                return await RefuseAsync(stream, sender, TopicRefusals.NotLive);
            case SendStart.Returned:
                await queueNews.TellReturnedOrLogAsync([(sender, turn.CorrelationId)]);
                return new SendReceipt(SendOutcome.Queued, Stream: stream.Number);
            case SendStart.Unshared:
                streamService.Release(stream);
                if (!turn.IsTheirWords)
                {
                    return SendReceipt.Refused(TopicRefusals.NoSuchConversation);
                }

                await queueNews.TellUnsharedOrLogAsync([(sender, turn.CorrelationId)]);
                return new SendReceipt(SendOutcome.Queued, Stream: stream.Number);
            case SendStart.Dropped when turn.IsTheirWords:
                return SendReceipt.Refused(TopicRefusals.NoSuchConversation);
            case SendStart.Started:
                await queueNews.TellStartedOrLogAsync(sender, stream);
                break;
        }

        return new SendReceipt(SendOutcome.Started, Stream: stream.Number);
    }

    private async Task<SendReceipt> QueueAsync(StreamKey stream, SenderSnapshot sender, TurnMessage turn)
    {
        switch (streamService.Enqueue(stream, sender, turn))
        {
            case Queueing.NotRunning:
                return SendReceipt.Refused(TopicRefusals.NoSuchConversation);
            case Queueing.Returned:
                await queueNews.TellReturnedOrLogAsync([(sender, turn.CorrelationId)]);
                break;
            case Queueing.Unshared:
                await queueNews.TellUnsharedOrLogAsync([(sender, turn.CorrelationId)]);
                break;
            default:
                await queueNews.TellOrLogAsync(sender);
                break;
        }

        return new SendReceipt(SendOutcome.Queued, Stream: stream.Number);
    }

    private async Task<SendReceipt> RefuseAsync(StreamKey stream, SenderSnapshot sender, string refusal)
    {
        logger.LogWarning("Refusing a send in conversation {ConversationId} (topic {TopicId}): {Reason}",
            sender.Conversation.ConversationId, stream.TopicId, refusal);
        streamService.Release(stream);
        if (refusal == TopicRefusals.SignedOut)
        {
            await ForgetIfNeverUsedAsync(sender);
        }

        return SendReceipt.Refused(refusal);
    }

    private const string NoSession = "Session not found. Please start a session first.";

    // The four below are for installed pages from before SendTurn, which read a send's reply on the send itself.
    public IAsyncEnumerable<ChatStreamMessage> SendMessage(
        string topicId,
        string message,
        string? correlationId,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference>? attachments,
        CancellationToken cancellationToken) =>
        SendAndFollow(topicId, new TurnMessage(message, correlationId, configPatch, attachments), cancellationToken);

    public IAsyncEnumerable<ChatStreamMessage> SendRerun(
        string topicId,
        string message,
        string? correlationId,
        AgentConfigPatch? configPatch,
        IReadOnlyList<AttachmentReference>? attachments,
        string rerunOf,
        CancellationToken cancellationToken) =>
        SendAndFollow(topicId, new TurnMessage(message, correlationId, configPatch, attachments, rerunOf), cancellationToken);

    public IAsyncEnumerable<ChatStreamMessage> SendSpoken(
        string topicId,
        string message,
        string? correlationId,
        AgentConfigPatch? configPatch,
        CancellationToken cancellationToken) =>
        SendAndFollow(topicId, new TurnMessage(message, correlationId, configPatch, null, Spoken: true), cancellationToken);

    public async IAsyncEnumerable<ChatStreamMessage> SendContinue(
        string topicId,
        string? correlationId,
        AgentConfigPatch? configPatch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (await SessionToContinueAsync(topicId) is { } session)
        {
            await RequireSomethingToContinueAsync(session);
        }

        await foreach (var chunk in SendAndFollow(
                           topicId, new TurnMessage(Continuation.Instruction, correlationId, configPatch, null, Continuation: true),
                           cancellationToken))
        {
            yield return chunk;
        }
    }

    private async IAsyncEnumerable<ChatStreamMessage> SendAndFollow(
        string topicId, TurnMessage turn, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var audience = streamService.AudienceOf(topicId);
        if (await SessionToContinueAsync(topicId) is not { } session)
        {
            yield return new ChatStreamMessage { Error = NoSession, IsComplete = true };
            yield break;
        }

        // Joined before the turn is sent, so no early reply chunk is lost, and with what came before it where it is
        // sent into another's stream.
        var place = streamService.OpenOrHold(topicId, SignedIn.Account);
        var joined = streamService.Join(topicId, StreamSeen.NothingOf(place.Stream.Number));
        if ((await TakeAsync(session, place, turn)).Refusal is { } refusal)
        {
            // Only words of the person's are given back.
            yield return new ChatStreamMessage
            {
                Error = refusal, IsComplete = place.Opened, RefusedSend = turn.IsTheirWords
            };
        }

        if (joined is not var (subscription, carried))
        {
            yield break;
        }

        // An approval it carried is the other person's, shown to them where it was asked. It ends when the
        // channel completes (nothing pending or queued), never on an IsComplete message.
        var reply = carried.Where(m => m.ApprovalRequest is null).ToAsyncEnumerable()
            .Concat(subscription.ReadAllAsync(cancellationToken));
        await foreach (var msg in WhileTheyMaySee(topicId, audience, reply).IgnoreCancellation(cancellationToken))
        {
            yield return msg;
        }
    }

    // Continue carries on a cut-off turn (stopped, or out of room) on a hidden ask (Continuation).
    private async Task RequireSomethingToContinueAsync(ChannelSession session)
    {
        var messages = await threadStore.GetMessagesAsync(new AgentKey(session.Identity.ConversationId, session.AgentId).ToString()) ?? [];
        if (!Continuation.CanCarryOn(messages))
        {
            throw new HubException(TopicRefusals.NothingToContinue);
        }
    }

    // Asked before anything of a turn is written, queued or emitted. The message a reroll answers, and the reply a
    // Continue carries on, are the conversation's last only while no other turn runs.
    private string? AdmissionRefusal(ChannelSession session, HeldPlace place, TurnMessage turn) =>
        !place.Opened && !turn.IsTheirWords ? TopicRefusals.ReplyRunning
        : NamesAnotherConversationsFile(session.Identity, turn.Attachments) ? TopicRefusals.NotYourFiles
        : null;

    // A conversation begun with a message its person was signed out of sending: they do not go on in it, so it is
    // not left listed empty, and nobody is told, since nothing was said there. Refused for any other reason, they
    // have their words back in it.
    private async Task ForgetIfNeverUsedAsync(SenderSnapshot sender)
    {
        var (household, agentId, chatId) = (SignedIn.TenantId, sender.AgentId, sender.Conversation.ChatId);
        if (await threadStore.GetTopicAsync(household, agentId, chatId, sender.TopicId) is { MessageCount: 0 })
        {
            // A side chat's line holds the main chat's before a word is said in it.
            await threadStore.DeleteAsync(new AgentKey(sender.Conversation.ConversationId, agentId));
            await threadStore.DeleteTopicAsync(household, agentId, chatId, sender.TopicId);
        }
    }
}
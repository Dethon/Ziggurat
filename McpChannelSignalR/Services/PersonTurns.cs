using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Exceptions;
using Domain.Monitor;
using Domain.Security;
using Mcp.Hosting;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

// Who sent a person's turn, as the hub knew them when it took the message: enough to send it and vouch
// for it with no hub call in hand, so a message held until the running turn ends leaves exactly as a
// live send would have. The session is the one the connection's assertion named, never the account,
// so a session signed out while the message waited sends nothing.
public sealed record SenderSnapshot(
    string TopicId,
    string? SessionId,
    Principal Principal,
    string DisplayName,
    ConversationIdentity Conversation,
    string AgentId,
    string SpaceSlug)
{
    public string UserId => Principal.UserId;

    // A chat-client turn acts for the account itself, never the name, which only labels it.
    public static SenderSnapshot Of(ForwardedAccount account, string displayName, string topicId, ChannelSession session) =>
        new(topicId, account.SessionId, account.PrincipalOn(ChannelIds.SignalR), displayName, session.Identity,
            session.AgentId, session.SpaceSlug ?? SpaceConfig.DefaultSlug);
}

// What a person's turn says, apart from who says it.
public sealed record TurnMessage(
    string Content,
    string? CorrelationId,
    AgentConfigPatch? ConfigPatch,
    IReadOnlyList<AttachmentReference>? Attachments,
    string? RerunOf = null,
    bool Continuation = false,
    // Said aloud in voice mode: answered under the voice rules and read back.
    bool Spoken = false,
    string? RetryOf = null,
    // Sent in a side chat: what went on in the main chat since it last read it, as the message was sent.
    SideChatNote? SideChat = null)
{
    // Words of theirs, which can wait, be handed back and be sent again: a reroll and a Continue are asked of the
    // reply that is there.
    public bool IsTheirWords => RerunOf is null && !Continuation;
}

// A sender the accounts service vouched for just now, with the assertion their turn carries.
public sealed record VouchedSender(SenderSnapshot Sender, ResolvedAccount Account);

// The person a turn may carry, or what the browser is told instead.
public abstract record Vouching;

public sealed record Vouched(ResolvedAccount Account) : Vouching;

public sealed record NotVouched(string Refusal) : Vouching;

// A person's turn sent from a snapshot of its sender: vouched for, written on the topic's stream and emitted to
// the agent. To one listening as it lands or to none: unheard, the message goes elsewhere (back to its sender, back
// to the queue, or kept as a failed turn), and a copy waiting for a quiet agent would run as well.
public sealed class PersonTurns(
    StreamService streamService,
    ChannelNotificationEmitter notificationEmitter,
    ISessionAccounts sessions,
    IThreadStateStore threads,
    TimeProvider time,
    ILogger<PersonTurns> logger)
{
    // Drawn for every page on the topic, refused or not: its person saw it waiting, and their page let go of it.
    public async Task<QueuedStart> StartAsync(QueuedMessage queued, Vouching vouching)
    {
        var at = time.GetUtcNow();
        await streamService.WriteMessageAsync(queued.Sender.TopicId, MessageOf(queued.Sender, queued.Message, at));
        return new QueuedStart(at, vouching switch
        {
            NotVouched refused => refused.Refusal,
            Vouched vouched when SendIfHeard(new VouchedSender(queued.Sender, vouched.Account), queued.Message) => null,
            _ => TopicRefusals.NotLive
        });
    }

    // Kept first, as the failed turn it is, so whoever looks once it was told finds it. One that could not be kept
    // is told all the same, or its turn would hold the stream open for good.
    public async Task RefuseAsync(QueuedTurn turn, DateTimeOffset drawnAt, string refusal)
    {
        var (queued, stream) = turn;
        var sender = queued.Sender;
        logger.LogWarning(
            "Queued message {MessageId} of conversation {ConversationId} (topic {TopicId}) is not sent: {Refusal}",
            queued.Id, sender.Conversation.ConversationId, sender.TopicId, refusal);
        try
        {
            var message = ChannelMessage.Of(ChannelIds.SignalR, NotificationOf(sender, queued.Message));
            await threads.KeepUnansweredAsync(
                new AgentKey(sender.Conversation.ConversationId, sender.AgentId),
                [PersonsMessage.OfNoRun(message, identity: null, channelHouseholdId: null, drawnAt)],
                new TurnEnding.Failed(refusal), time.GetUtcNow());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Refused message {MessageId} in topic {TopicId} could not be kept", queued.Id, sender.TopicId);
        }

        await streamService.FailAsync(stream, sender.Conversation.ConversationId, refusal);
    }

    // The accounts service's word for a person, asked afresh for every turn, which the turn carries to
    // the agent: the connection's own assertion was checked as it arrived and lives ten minutes, while
    // a chat client stays connected for hours. Asked for the session that assertion named, never for
    // the account by its id, so a session revoked since starts no turn (TopicRefusals.SignedOut); one the
    // service could not answer now — unreachable — is TopicRefusals.Unvouched. Either way no turn leaves.
    public async Task<Vouching> VouchingAsync(string userId, string? sessionId, CancellationToken ct)
    {
        if (sessionId is null)
        {
            return new NotVouched(TopicRefusals.SignedOut);
        }

        try
        {
            return await sessions.SessionAsync(userId, sessionId, ct) switch
            {
                SessionStanding.Live live => new Vouched(live.Person),
                // Sent, for the agent to refuse as suspended: here it would read as signed out.
                SessionStanding.Suspended suspended => new Vouched(suspended.Person),
                _ => new NotVouched(TopicRefusals.SignedOut)
            };
        }
        catch (AccountsUnavailableException ex)
        {
            logger.LogWarning(ex, "The accounts service could not vouch for account {UserId}; its turn is not sent", userId);
            return new NotVouched(TopicRefusals.Unvouched);
        }
    }

    // Static, with the time handed in, since the stream service draws a steer's message too and cannot
    // depend on this, which writes on it.
    public static ChatStreamMessage MessageOf(SenderSnapshot sender, TurnMessage message, DateTimeOffset at) => new()
    {
        Content = message.Content,
        UserMessage = new UserMessageInfo(sender.UserId, at, sender.DisplayName, message.CorrelationId),
        Attachments = message.Attachments
    };

    public bool SendIfHeard(VouchedSender vouched, TurnMessage message) =>
        notificationEmitter.EmitIfLive(
            NotificationOf(vouched.Sender, message) with { Assertion = vouched.Account.Assertion });

    // To come in at the running turn's next tool boundary. It goes under its queued id as its turn's key, which the
    // agent answers every reply of that turn under, so the stream can tell the steer's answer (a refusal as it
    // arrived) from the running turn's.
    public bool SteerIfHeard(VouchedSender vouched, QueuedMessage steer) =>
        notificationEmitter.EmitIfLive(
            NotificationOf(vouched.Sender, steer.Message) with
            {
                Assertion = vouched.Account.Assertion,
                Steer = true,
                TurnKey = steer.Id
            });

    private ChannelMessageNotification NotificationOf(SenderSnapshot sender, TurnMessage message) => new()
    {
        ConversationId = sender.Conversation.ConversationId,
        Sender = sender.DisplayName,
        Principal = sender.Principal,
        Content = message.Content,
        AgentId = sender.AgentId,
        ConfigPatch = message.ConfigPatch,
        RerunOf = message.RerunOf,
        RetryOf = message.RetryOf,
        Continuation = message.Continuation,
        Spoken = message.Spoken,
        Attachments = message.Attachments,
        SentAs = message.CorrelationId,
        SideChat = message.SideChat,
        Timestamp = time.GetUtcNow()
    };
}
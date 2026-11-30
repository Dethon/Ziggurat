using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using Domain.Security.Signing;
using Infrastructure.Clients.Channels;

namespace Tests.Integration.Fixtures;

// The agent's side of a built app's ask, over the wire as the agent itself has it: the turn it is sent, its
// answer, and the ask's images fetched.
public static class AskTurns
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(20);

    public static async Task<ChannelMessage> NextTurnAsync(McpChannelConnection agent)
    {
        using var cts = new CancellationTokenSource(_wait);
        return await agent.Messages.FirstAsync(cts.Token);
    }

    public static async Task ReplyAsync(McpChannelConnection agent, ChannelMessage turn, string text)
    {
        await SendAsync(agent, turn, ReplyContentType.Text, text);
        await SendAsync(agent, turn, ReplyContentType.StreamComplete, "", isComplete: true);
    }

    public static Task SendAsync(
        McpChannelConnection agent, ChannelMessage turn, ReplyContentType type, string content, string messageId = "resp_2",
        bool isComplete = false) =>
        agent.SendReplyAsync(new SendReplyParams
        {
            ConversationId = turn.ConversationId,
            Content = content,
            ContentType = type,
            IsComplete = isComplete,
            MessageId = messageId,
            TurnKey = turn.TurnKey,
            AgentInitiated = false
        }, CancellationToken.None);

    // An image fetched as the agent fetches it for a turn of this person's: its context in the call's _meta,
    // signed by the agent's call tokens for the identity the turn was admitted as.
    public static Task<byte[]?> FetchAsync(
        McpChannelConnection agent, AttachmentReference image, ChannelMessage turn, Account person) =>
        agent.FetchAttachmentAsync(image.Id, new ConversationContext(
            turn.AgentId!, turn.ConversationId, person.UserId, new ReplyTarget(AppChannels.Apps, turn.ConversationId))
        {
            Identity = IdentityClaims.Person(person.UserId, person.TenantId, AppChannels.Apps, [])
        }, CancellationToken.None);
}
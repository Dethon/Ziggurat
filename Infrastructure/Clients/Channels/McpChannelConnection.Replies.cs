using Domain.DTOs.Channel;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Clients.Channels;

public sealed partial class McpChannelConnection
{
    public async Task<ReplyReceipt> SendReplyAsync(SendReplyParams reply, CancellationToken ct)
    {
        var replies = BeginReply();
        try
        {
            return await SendReplyAsync(replies.Client, reply, ct);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // Its client was let go of under it. Nobody stopped the turn, which a cancellation would say, and
            // it is not resent, since it may have arrived.
            throw new IOException(
                $"The connection to {ChannelId} was given up while a reply was on its way, so whether it arrived is unknown", ex);
        }
        finally
        {
            replies.End();
        }
    }

    private async Task<ReplyReceipt> SendReplyAsync(McpClient client, SendReplyParams reply, CancellationToken ct)
    {
        // Hand-built (channels.md); ContentType.ToString() is the JsonStringEnumConverter spelling.
        var result = await client.CallToolAsync(
            ChannelProtocol.SendReplyTool,
            new Dictionary<string, object?>
            {
                ["conversationId"] = reply.ConversationId,
                ["content"] = reply.Content,
                ["contentType"] = reply.ContentType.ToString(),
                ["isComplete"] = reply.IsComplete,
                ["messageId"] = reply.MessageId,
                ["turnKey"] = reply.TurnKey,
                ["agentInitiated"] = reply.AgentInitiated
            },
            cancellationToken: ct);
        var said = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;

        // A refusal comes back as IsError, not a throw (the channel's call-tool error filter), and is no receipt:
        // the reply is on nobody's screen.
        return result.IsError == true
            ? throw new InvalidOperationException($"{ChannelProtocol.SendReplyTool} was refused by {ChannelId}: {said}")
            : ReplyReceipt.Parse(said);
    }

    // Counted before it is sent, so its client is not let go of under it. A client just let go of has been
    // replaced, or there is none.
    private ChannelReplies BeginReply()
    {
        while (_replies is { } replies)
        {
            if (replies.TryBegin())
            {
                return replies;
            }

            if (ReferenceEquals(_replies, replies))
            {
                break;
            }
        }

        throw NotConnected();
    }
}
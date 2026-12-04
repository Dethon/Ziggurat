using Domain.DTOs.Channel;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Clients.Channels;

// send_reply, through whichever client its replies are counted on (ChannelReplies).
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

    private static async Task<ReplyReceipt> SendReplyAsync(McpClient client, SendReplyParams reply, CancellationToken ct)
    {
        // Hand-built on the per-chunk hot path, sparing ToArguments's reflection (channels.md): byte-identical
        // to it, ContentType.ToString() being the JsonStringEnumConverter spelling.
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
        return ReplyReceipt.Parse(result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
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
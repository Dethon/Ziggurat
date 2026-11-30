namespace Domain.DTOs;

public enum ReplyContentType
{
    Text,
    Reasoning,
    Error,
    StreamComplete,

    // A tool call as the model wrote it, and its answer once it ran: a ToolCallStep as JSON
    // (ChannelProtocol.SerializerOptions). Sent only to a channel that shows them
    // (IChannelConnection.ShowsToolCalls), since a server from before these cannot read them.
    ToolCall,
    ToolResult,

    // Something the turn says beside its answer for the server that sent it (TurnDataContent): JSON that only
    // that server reads, collected whole and in order on its reply (Mcp.Hosting's TurnReply.Data) whatever the
    // turn came to. Never a reply to a person: no first reply, and made only for a turn whose server asked, whose
    // one target that server is (a check's ask, on the apps channel), since a server from before these refuses
    // the whole send_reply.
    Data
}
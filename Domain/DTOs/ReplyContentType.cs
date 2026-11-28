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

    // The writes a check's app turn made nowhere since the last such chunk: a JSON array of AppAskWrite
    // (ChannelProtocol.SerializerOptions). Sent on a check's ask alone, whose one target is the apps channel,
    // as each call returns, so a turn that then fails has already said them.
    MockedWrites
}
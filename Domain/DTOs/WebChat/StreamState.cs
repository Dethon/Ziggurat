namespace Domain.DTOs.WebChat;

public record StreamState(
    bool IsProcessing,
    IReadOnlyList<ChatStreamMessage> BufferedMessages,
    string CurrentMessageId,
    string? CurrentPrompt,
    string? CurrentSenderId,
    // Which of the topic's streams this is (SendReceipt.Stream).
    long? Stream = null,
    // What the prompt was sent as (TurnRequest.SentAs), as its message on the stream says it.
    string? CurrentPromptSentAs = null);
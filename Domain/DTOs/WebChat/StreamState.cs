namespace Domain.DTOs.WebChat;

public record StreamState(
    bool IsProcessing,
    IReadOnlyList<ChatStreamMessage> BufferedMessages,
    string CurrentMessageId,
    string? CurrentPrompt,
    string? CurrentSenderId,
    // Which of the topic's streams this is (SendReceipt.Stream).
    long? Stream = null);
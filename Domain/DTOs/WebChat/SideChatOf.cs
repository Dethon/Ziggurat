namespace Domain.DTOs.WebChat;

// What a side chat was opened beside: the topic that holds it, and that topic's conversation. Strings both, and neither
// called ChatId or ThreadId: the store's scripts put a record's wide ids back by the first such name in it
// (TopicRecordScripts).
public sealed record SideChatOf(string TopicId, string ConversationId);
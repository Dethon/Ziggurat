namespace Domain.DTOs.WebChat;

// What a side chat was opened beside: the topic that holds it, that topic's conversation, and the last message of it
// the side chat's own line began with (none where nothing had been said). Strings all, and none of them called ChatId
// or ThreadId: the store's scripts put a record's wide ids back by the first such name in it (TopicRecordScripts).
public sealed record SideChatOf(string TopicId, string ConversationId, string? From);
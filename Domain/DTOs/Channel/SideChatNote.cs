using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// What a message sent in a side chat carries of the main chat, as it stood when it was sent (MainChatNews): the last
// message the side chat has read of it (none where it holds nothing), what went on there since the side chat last read
// it, and whether a reply is still being written there. Kept with the message, as its recall block is.
[PublicAPI]
public sealed record SideChatNote(string? Through, string? News, bool Replying);
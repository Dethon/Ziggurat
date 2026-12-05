using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// What raised an agent-initiated message. `ScheduleId` keeps its position and its wire name because
// every emitter and every reader already spells it; a watch fills `WatchId` instead and leaves the
// schedule slot null, so nothing that reads a schedule id can mistake one for the other. `Title` is
// what a conversation minted for the fire is named after — a watch has a human name, a schedule
// never had one and keeps its old label. `WrittenIn` is the conversation whose turn last wrote the
// schedule or watch, as its server recorded it from that write's own call and never from what was
// written: the fire works in that conversation's sandbox workspace. Null on a fire of something
// written before servers kept it, and on what nobody wrote (a login wake, a download).
[PublicAPI]
public record MessageOrigin(
    MessageOriginKind Kind, string? ScheduleId, string? WatchId = null, string? Title = null,
    ConversationRef? WrittenIn = null);
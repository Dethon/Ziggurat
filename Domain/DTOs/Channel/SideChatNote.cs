using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// What a message sent in a side chat carries of the main chat. The hub says whether its sender still reads that one
// (ReadsMain), and the agent the rest as the message's turn starts (SideChatLine.CatchUp): whether part of what the side
// chat had read there is gone, and whether a reply is being written there, with what no message holds of it yet. Kept
// with the message, as its recall block is.
[PublicAPI]
public sealed record SideChatNote(
    bool ReadsMain, bool Rewritten = false, bool Replying = false, string? UnderWay = null);
using Domain.Prompts;
using Domain.Skills;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents.ChatClients;

// A turn as it is asked of a host: the model that answers it, the conversation it reads, and where what it
// costs is told. `media` holds the bytes its messages carry, null for a client with no wire of its own to
// put them back on.
internal sealed record ModelRequest(
    OpenRouterHost Provider,
    string Model,
    ChatOptions? Options,
    SentConversation Conversation,
    RequestLedger Ledger,
    HeldMedia.Request? Media,
    Func<ChatMessage, bool> WorkedPersistently)
{
    // Last, on what is left to send: a preload is recorded as a pair and sent as a note, and
    // everything before — who is speaking, what is pinned, what a group weighs — is asked of
    // the record, where the last user-role message is still the person's.
    // A turn spoken in WebChat's voice mode reads the voice rules beside it, and a conversation
    // worked persistently what that asks of it where the mode began, both placed before the
    // preload note is so that note still lands ahead of the whole request.
    public IReadOnlyList<ChatMessage> WithNotes(IReadOnlyList<ChatMessage> kept) => SkillPreloadNote.AsSent(
        PersistentTurnNote.AsSent(SpokenTurnNote.AsSent(kept, Options?.Instructions), WorkedPersistently));

    // As it goes to the model: its clips where a provider takes them, and no bytes in its text.
    public IReadOnlyList<ChatMessage> OnTheWire(IReadOnlyList<ChatMessage> noted) =>
        MediaInputParts.AsSent(Media is null ? noted : Media.Named(noted));
}
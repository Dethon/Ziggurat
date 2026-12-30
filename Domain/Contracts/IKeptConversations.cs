using Domain.Channels;

namespace Domain.Contracts;

// What a server keeps of each conversation — a sandbox its workspace, its /tmp and whatever is still
// running for it, the apps server its working copies — as the agent's sweep needs it: which
// conversations it keeps anything of, and the end of one that is gone. The server never decides a
// conversation is gone: only the agent knows.
public interface IKeptConversations
{
    // Names no conversation spells (a directory made by hand) are left out, and so left alone.
    Task<IReadOnlyList<KeptConversation>> ListAsync(CancellationToken ct);

    // What is kept of it ended and removed. Dropping one it keeps nothing of changes nothing.
    // household: as listed.
    Task DropAsync(ConversationKey conversation, string? household, CancellationToken ct);
}

// Household: whose conversation it is, said by a server that keeps every household's; none by one that is
// a household's own.
public sealed record KeptConversation(ConversationKey Conversation, string? Household = null);
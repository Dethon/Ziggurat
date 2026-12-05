using Domain.Channels;

namespace Domain.Contracts;

// What a sandbox keeps of each conversation — a workspace, a /tmp, whatever is still running for
// it — as the agent's sweep needs it: which conversations it keeps anything of, and the end of one
// that is gone. The sandbox never decides a conversation is gone: only the agent knows.
public interface IKeptConversations
{
    // Names no conversation spells (a directory made by hand) are left out, and so left alone.
    Task<IReadOnlyList<ConversationKey>> ListAsync(CancellationToken ct);

    // Its processes killed, then its workspace and /tmp removed. Dropping one it keeps nothing of
    // changes nothing.
    Task DropAsync(ConversationKey conversation, CancellationToken ct);
}
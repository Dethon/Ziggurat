using Domain.DTOs.Channel;

namespace Domain.Channels;

// Whose command the sandbox is running, and where its files are. The two are the same conversation
// but for a fire, which is a conversation of its own working in the workspace of the one that wrote
// its schedule or watch: its processes are told apart by the first, its home is the second.
public sealed record CommandSession(ConversationKey Conversation, ConversationKey Workspace)
{
    // Null where the turn names no conversation, or a workspace that has no key.
    public static CommandSession? TryOf(ConversationContext? turn) =>
        ConversationKey.TryOf(turn) is { } conversation && ConversationKey.TryOf(turn!.Workspace) is { } workspace
            ? new CommandSession(conversation, workspace)
            : null;
}
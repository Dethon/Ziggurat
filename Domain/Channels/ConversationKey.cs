using Domain.DTOs.Channel;

namespace Domain.Channels;

// A conversation as one path segment: what the sandbox names a conversation's own directory by, and
// what tells one conversation's commands from another's. The agent and the conversation are each
// spelled with letters, digits and `-` as they are and every other character as `_` and its code
// unit, joined by the one `.` the spelling leaves free — so no two conversations share a key, which
// the upload directory's spelling (`:` to `-`) cannot promise: `7:42` and `7-42` land together there.
// A type rather than a string, so nothing downstream is handed a spelling nobody checked.
public sealed record ConversationKey
{
    // A directory name holds 255 bytes; what is left over is for whoever suffixes the key.
    private const int MaxLength = 200;

    private ConversationKey(string segment) => Segment = segment;

    public string Segment { get; }

    public static ConversationKey? TryOf(ConversationContext? conversation) =>
        conversation is null ? null : TryOf(conversation.AgentId, conversation.ConversationId);

    public static ConversationKey? TryOf(ConversationRef? conversation) =>
        conversation is null ? null : TryOf(conversation.AgentId, conversation.ConversationId);

    public static ConversationKey? TryOf(string? agentId, string? conversationId)
    {
        if (string.IsNullOrEmpty(agentId) || string.IsNullOrEmpty(conversationId))
        {
            return null;
        }

        var segment = $"{Spell(agentId)}.{Spell(conversationId)}";
        return segment.Length > MaxLength ? null : new ConversationKey(segment);
    }

    public override string ToString() => Segment;

    // A leading `-` is spelled out too: a key is handed to commands, which would read it as an option.
    private static string Spell(string part) =>
        string.Concat(part.Select((c, at) =>
            char.IsAsciiLetterOrDigit(c) || (c == '-' && at > 0) ? c.ToString() : $"_{(int)c:x4}"));
}
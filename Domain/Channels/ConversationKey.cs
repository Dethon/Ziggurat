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

    // A key as the sandbox handed it back, or null for a name no conversation spells. Decoded and
    // spelled again: only a spelling this type would itself produce is a key, so nothing is read
    // out of a directory somebody made by hand.
    public static ConversationKey? TryRead(string? segment) =>
        segment?.Split('.') is [var agent, var conversation]
        && Unspell(agent) is { } agentId && Unspell(conversation) is { } conversationId
        && TryOf(agentId, conversationId) is { } key && key.Segment == segment
            ? key
            : null;

    // The conversation the key spells. The spelling is one-to-one, so this is the one it was made of.
    public ConversationRef Conversation =>
        Segment.Split('.') is [var agent, var conversation]
            ? new ConversationRef(Unspell(agent)!, Unspell(conversation)!)
            : throw new InvalidOperationException("A conversation key is always two spelled parts.");

    public override string ToString() => Segment;

    private static string? Unspell(string part)
    {
        var read = new System.Text.StringBuilder();
        for (var at = 0; at < part.Length; at++)
        {
            if (part[at] != '_')
            {
                read.Append(part[at]);
                continue;
            }

            if (at + 4 >= part.Length
                || !ushort.TryParse(part.AsSpan(at + 1, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var unit))
            {
                return null;
            }

            read.Append((char)unit);
            at += 4;
        }

        return read.ToString();
    }

    // A leading `-` is spelled out too: a key is handed to commands, which would read it as an option.
    private static string Spell(string part) =>
        string.Concat(part.Select((c, at) =>
            char.IsAsciiLetterOrDigit(c) || (c == '-' && at > 0) ? c.ToString() : $"_{(int)c:x4}"));
}
using Domain.Conversations;
using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Prompts;

// The voice rules as a turn spoken in WebChat's voice mode is sent them: one user-role message
// ahead of that turn's own, written onto the copy that goes to the wire and never stored.
//
// Not the instructions, where a satellite's conversation reads them: a channel's sections are
// decided once for a conversation group (PromptAudience), because the instructions are the cached
// prefix of every request and a WebChat conversation is mostly typed. Here one turn of such a
// conversation is spoken and the next may be typed again, so the rules ride beside the turn they
// govern and leave with it. Everything before the note is byte-for-byte what a typed turn sends,
// and every request of the spoken turn's own tool loop carries the note in the same place.
//
// A user-role message for the reason SkillPreloadNote is one: it is the one item every provider
// passes through where it was put, and a system or developer item is hoisted to the head of the
// conversation by some, which moves the cached prefix.
//
// The lead is unmeasured wording (.scratch/webchat-voice-mode/spec.md): the suite proves the note
// is sent, and only the eval's voice scenarios can say how well a model obeys rules that arrive
// this way.
public static class SpokenTurnNote
{
    public const string Lead =
        "[By the host: the next message was spoken aloud, and your reply to it is read back by text to " +
        "speech. The rules below govern your reply to it, and only that reply.]";

    private static readonly string _text = $"{Lead}\n\n{VoicePrompt.Instructions}";

    // The conversation as sent: itself unless the turn in flight is a spoken one, read by an agent
    // whose instructions do not already carry the rules (one a household has answer aloud does).
    public static IReadOnlyList<ChatMessage> AsSent(IReadOnlyList<ChatMessage> messages, string? instructions)
    {
        var turn = messages.ToList().FindLastIndex(Transcript.StartsPersonsTurn);
        if (turn < 0 || !messages[turn].IsSpoken() || ReadsTheRules(messages, instructions))
        {
            return messages;
        }

        return [.. messages.Take(turn), new ChatMessage(ChatRole.User, _text), .. messages.Skip(turn)];
    }

    private static bool ReadsTheRules(IReadOnlyList<ChatMessage> messages, string? instructions) =>
        instructions?.Contains(VoicePrompt.Instructions, StringComparison.Ordinal) == true
        || messages.Any(m => m.Role == ChatRole.System
                             && m.Text.Contains(VoicePrompt.Instructions, StringComparison.Ordinal));
}
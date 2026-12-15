using Domain.Conversations;
using Microsoft.Extensions.AI;

namespace Domain.Prompts;

// What persistent mode asks, as a turn worked in it is sent it: one user-role message ahead of that
// turn's own, written onto the copy that goes to the wire and never stored.
//
// Beside the turn for the reason the voice rules of a spoken turn are (SpokenTurnNote): the effort is
// picked message by message, so one turn of a conversation is persistent and the next may not be,
// while the instructions are the cached prefix of every request. Everything before the note is
// byte-for-byte what a turn at a fixed effort sends, and every request of the turn's own tool loop
// carries the note in the same place.
//
// The caller says whether the turn is persistent: that is an effort and a model that takes it, which
// the chat client alone knows (OpenRouterChatClient).
public static class PersistentTurnNote
{
    public static readonly string Lead = PersistentPrompt.Lead;

    private static readonly string _text = $"{Lead}\n\n{PersistentPrompt.Instructions}";

    public static IReadOnlyList<ChatMessage> AsSent(IReadOnlyList<ChatMessage> messages)
    {
        var turn = messages.ToList().FindLastIndex(Transcript.StartsPersonsTurn);
        return turn < 0
            ? messages
            : [.. messages.Take(turn), new ChatMessage(ChatRole.User, _text), .. messages.Skip(turn)];
    }
}
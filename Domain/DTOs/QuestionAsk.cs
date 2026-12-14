using Domain.DTOs.Channel;

namespace Domain.DTOs;

// One question the model puts to the person its turn acts for, in the middle of that turn. Not an
// approval: nothing waits on a yes, and the answer is the person's own words — one of the choices
// offered, or anything else they write. The id is the question's own wherever it is shown; the turn
// is whose question it is, a field of the ask as an approval's is, never read off the call in flight.
public record QuestionAsk(
    string QuestionId,
    string ConversationId,
    string Question,
    IReadOnlyList<string> Choices,
    ConversationContext? Turn)
{
    public Account? Asker => Principal.Of(Turn)?.Account;

    public static QuestionAsk For(
        string conversationId, string question, IReadOnlyList<string> choices, ConversationContext? turn) =>
        new(Guid.NewGuid().ToString("N"), conversationId, question, choices, turn);
}
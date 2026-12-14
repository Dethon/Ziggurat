using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// ask_question as it crosses to a channel server: the model's question for the turn's person, with
// the choices it offers them, if any. Whoever is asked may always answer in words of their own.
[PublicAPI]
public record AskQuestionParams
{
    public required string QuestionId { get; init; }
    public required string ConversationId { get; init; }
    public required string Question { get; init; }
    public IReadOnlyList<string> Choices { get; init; } = [];
}

// What the channel answers with, as JSON in the call's text: the person's words, or none when nobody
// answered there — it could be shown to nobody, the channel gave up waiting, or the turn was stopped.
// An object rather than bare text, so no answer a person can type reads as "nobody answered".
[PublicAPI]
public record QuestionAnswer
{
    public string? Answer { get; init; }
}
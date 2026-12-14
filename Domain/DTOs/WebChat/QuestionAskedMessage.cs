namespace Domain.DTOs.WebChat;

// The model's question for the turn's person (domain__person__ask) as a page draws it: the choices it
// offers, any of which answers it by its own text, beside words of the person's own. AskedBy is the
// account whose question it is, the only one who may answer it; null for a turn acting for nobody,
// which the topic's own rule answers, as an approval's is.
public record QuestionAskedMessage(
    string QuestionId,
    string Question,
    IReadOnlyList<string>? Choices = null,
    string? AskedBy = null);
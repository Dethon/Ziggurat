using System.Collections.Immutable;
using Domain.DTOs.WebChat;

namespace WebChat.Client.State.Question;

// One of the model's questions waiting for its person, in the topic it was asked in.
public sealed record PendingQuestion(string TopicId, QuestionAskedMessage Asked);

public sealed record QuestionState
{
    // Every question still waiting, oldest first. Several wait at once: a model asks two things in
    // one message, and each is answered by its own id.
    public ImmutableList<PendingQuestion> Pending { get; init; } = [];

    public static QuestionState Initial => new();
}

// A card as the person looking at it sees it: theirs to answer, or someone else's to read. A question
// acting for nobody is answered by its topic's own rule, which the hub keeps.
public sealed record QuestionCard(QuestionAskedMessage Asked, bool Answerable)
{
    public static IReadOnlyList<QuestionCard> In(QuestionState state, string? topicId, string? viewerId) =>
    [
        .. state.Pending
            .Where(p => p.TopicId == topicId)
            .Select(p => new QuestionCard(p.Asked, p.Asked.AskedBy is not { } asker || asker == viewerId))
    ];
}
using System.Collections.Immutable;
using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.State.Streaming;

public sealed record StreamingContent
{
    public string Content { get; init; } = "";
    public string? Reasoning { get; init; }
    public IReadOnlyList<ToolCallStep>? Tools { get; init; }
    public string? CurrentMessageId { get; init; }

    public bool HasContent =>
        !string.IsNullOrEmpty(Content) ||
        Tools is { Count: > 0 } ||
        !string.IsNullOrEmpty(Reasoning);

    // The message being written, where the conversation's own do not hold it. One they hold is drawn from
    // there: a kept message is never written through the live buffer again (a late chunk updates its
    // bubble), so a live copy under its id is the sampled content of a moment ago, which would draw it
    // twice until the next tick.
    public ChatMessageModel? NotYetIn(IReadOnlyList<ChatMessageModel> stored) =>
        HasContent && (CurrentMessageId is null || stored.All(m => m.MessageId != CurrentMessageId))
            ? new ChatMessageModel
            {
                Role = "assistant",
                Content = Content,
                Reasoning = Reasoning,
                Tools = Tools,
                MessageId = CurrentMessageId
            }
            : null;
}

// The turns running on a topic's stream, as far as it has told: a person's, one at a time, and those services
// started beside it.
public sealed record RunningTurns(bool Persons = false, int Services = 0)
{
    public bool Any => Persons || Services > 0;
}

public sealed record StreamingState
{
    public ImmutableDictionary<string, StreamingContent> StreamingByTopic { get; init; }
        = ImmutableDictionary<string, StreamingContent>.Empty;

    public ImmutableHashSet<string> StreamingTopics { get; init; } = [];

    public ImmutableDictionary<string, RunningTurns> TurnsByTopic { get; init; }
        = ImmutableDictionary<string, RunningTurns>.Empty;

    public RunningTurns TurnsOn(string topicId) => TurnsByTopic.GetValueOrDefault(topicId) ?? new RunningTurns();

    public static StreamingState Initial => new();
}
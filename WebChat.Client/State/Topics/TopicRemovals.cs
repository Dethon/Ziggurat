using System.Collections.Immutable;
using Domain.DTOs.WebChat;
using WebChat.Client.Models;

namespace WebChat.Client.State.Topics;

// A delete is not a range change, so the range a page was asked for cannot see it: a page read before the
// delete committed and landing after would resurrect the row the server has already confirmed gone. So would
// one read before the topic was archived out of the list. Each removal is numbered, so a landing page drops
// exactly the rows gone since it was asked for: a later answer that still carries the topic is the server's
// own word that it belongs there.
public sealed record TopicRemovals
{
    public static readonly TopicRemovals None = new();

    private long Count { get; init; }

    private ImmutableDictionary<string, long> At { get; init; } = ImmutableDictionary<string, long>.Empty;

    public TopicRemovals With(string topicId) => new() { Count = Count + 1, At = At.SetItem(topicId, Count + 1) };

    // What a page asked for when only `asked` had been removed still holds.
    public IReadOnlyList<StoredTopic> LeaveOf(TopicPage page, TopicRemovals asked) =>
        [.. page.Topics.Where(topic => At.GetValueOrDefault(topic.TopicId) <= asked.Count).Select(StoredTopic.FromMetadata)];
}
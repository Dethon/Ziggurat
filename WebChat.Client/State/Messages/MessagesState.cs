using WebChat.Client.Models;

namespace WebChat.Client.State.Messages;

// Every conversation the page holds a copy of. What one shows is PageConversation's; the sets below are the
// same said across all of them, for whoever draws or watches more than one.
public sealed class MessagesState
{
    private readonly IReadOnlyDictionary<string, PageConversation> _byTopic;

    private MessagesState(IReadOnlyDictionary<string, PageConversation> byTopic)
    {
        _byTopic = byTopic;
        MessagesByTopic = byTopic.Where(t => t.Value.IsDrawn).ToDictionary(t => t.Key, t => t.Value.Messages);
        LoadedTopics = byTopic.Where(t => t.Value.IsLoaded).Select(t => t.Key).ToHashSet();
        RestoredTopics = byTopic.Where(t => t.Value.IsTheDevicesCopy).Select(t => t.Key).ToHashSet();
    }

    public static MessagesState Initial { get; } = new(new Dictionary<string, PageConversation>());

    public IReadOnlyDictionary<string, IReadOnlyList<ChatMessageModel>> MessagesByTopic { get; }

    public IReadOnlySet<string> LoadedTopics { get; }

    // Topics whose messages are the device's copy from the last visit, not yet the hub's: drawn, and
    // read again from the hub the first time it can be asked, which takes the topic out of here.
    public IReadOnlySet<string> RestoredTopics { get; }

    public PageConversation For(string topicId) => _byTopic.GetValueOrDefault(topicId, PageConversation.Nothing);

    internal MessagesState Take(ConversationArrival arrival)
    {
        var shown = For(arrival.TopicId);
        var next = shown.Take(arrival);
        return ReferenceEquals(next, shown) ? this : new MessagesState(_byTopic.With(arrival.TopicId, next));
    }

    internal MessagesState Clear() =>
        new(_byTopic.ToDictionary(t => t.Key, t => t.Value.Take(new ClearMessages(t.Key))));
}
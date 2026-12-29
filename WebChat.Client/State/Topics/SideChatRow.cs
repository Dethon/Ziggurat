using WebChat.Client.Models;

namespace WebChat.Client.State.Topics;

// A side chat as the open conversation lists it. The one on screen is read and answered where it stands, so it is never
// marked as waiting.
public sealed record SideChatRow(StoredTopic Topic, bool Open, bool Running, bool Asking, int Unread)
{
    public static IReadOnlyList<SideChatRow> Of(
        TopicsState state, IReadOnlySet<string> streaming, IReadOnlySet<string> asking) =>
        [.. state.SideChatsOf(state.SelectedTopicId).Select(topic =>
        {
            var open = topic.TopicId == state.OpenSideChat?.TopicId;
            return new SideChatRow(
                topic, open, streaming.Contains(topic.TopicId),
                Asking: !open && asking.Contains(topic.TopicId),
                Unread: open ? 0 : topic.UnreadCount);
        })];
}
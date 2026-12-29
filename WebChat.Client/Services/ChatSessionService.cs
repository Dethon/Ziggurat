using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.State.Connection;

namespace WebChat.Client.Services;

public sealed class ChatSessionService(
    IChatLiveConnection liveConnection, ConnectionStore connectionStore) : IChatSessionService
{
    // By topic, the connection its session was last started on, which is current on no other: the hub holds its
    // sessions in memory, and the one a page comes back to after a deploy holds none.
    private readonly Dictionary<string, int> _startedOn = [];

    public async Task<SessionStart> StartSessionAsync(StoredTopic topic)
    {
        var epoch = connectionStore.State.Epoch;
        var started = await liveConnection.InvokeAsync<bool>(
            "StartSession", topic.AgentId, topic.TopicId, topic.ChatId, topic.ThreadId, topic.Name);
        if (!started.IsLive)
        {
            return SessionStart.NotLive;
        }

        if (!started.Value)
        {
            return SessionStart.Refused;
        }

        _startedOn[topic.TopicId] = epoch;
        return SessionStart.Started;
    }

    public async Task<SessionStart> EnsureCurrentAsync(StoredTopic topic) =>
        _startedOn.TryGetValue(topic.TopicId, out var epoch) && epoch == connectionStore.State.Epoch
            ? SessionStart.Started
            : await StartSessionAsync(topic);

    public void ClearSessions() => _startedOn.Clear();
}
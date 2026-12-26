using WebChat.Client.Contracts;
using WebChat.Client.Models;

namespace WebChat.Client.Services;

public sealed class ChatSessionService(IChatLiveConnection liveConnection) : IChatSessionService
{
    private string? _currentTopicId;

    public async Task<SessionStart> StartSessionAsync(StoredTopic topic)
    {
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

        _currentTopicId = topic.TopicId;
        return SessionStart.Started;
    }

    public async Task<SessionStart> EnsureCurrentAsync(StoredTopic topic) =>
        _currentTopicId == topic.TopicId ? SessionStart.Started : await StartSessionAsync(topic);

    public void ClearSession() => _currentTopicId = null;
}
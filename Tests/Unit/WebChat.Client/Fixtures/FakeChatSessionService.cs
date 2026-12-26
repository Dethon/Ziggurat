using WebChat.Client.Contracts;
using WebChat.Client.Models;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed class FakeChatSessionService(CallRecorder? recorder = null) : IChatSessionService
{
    // Set to answer not live for every call, the way a transport between connections does.
    public bool NotLive { get; set; }

    public Task<SessionStart> StartSessionAsync(StoredTopic topic)
    {
        recorder?.Record($"start-session:{topic.TopicId}");
        return Task.FromResult(NotLive ? SessionStart.NotLive : SessionStart.Started);
    }

    // Which session is current is ChatSessionService's to know (ChatSessionServiceTests).
    public Task<SessionStart> EnsureCurrentAsync(StoredTopic topic) => StartSessionAsync(topic);

    public void ClearSession()
    {
    }
}
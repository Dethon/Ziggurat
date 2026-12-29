using WebChat.Client.Contracts;
using WebChat.Client.Models;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed class FakeChatSessionService(CallRecorder? recorder = null) : IChatSessionService
{
    // Set to answer not live for every call, the way a transport between connections does.
    public bool NotLive { get; set; }

    // Holds the answer open, so a test can see what is asked without waiting for it.
    public TaskCompletionSource? Gate { get; set; }

    public async Task<SessionStart> StartSessionAsync(StoredTopic topic)
    {
        recorder?.Record($"start-session:{topic.TopicId}");
        if (Gate is not null)
        {
            await Gate.Task;
        }

        return NotLive ? SessionStart.NotLive : SessionStart.Started;
    }

    // Which session is current is ChatSessionService's to know (ChatSessionServiceTests).
    public Task<SessionStart> EnsureCurrentAsync(StoredTopic topic) => StartSessionAsync(topic);

    public void ClearSessions()
    {
    }
}
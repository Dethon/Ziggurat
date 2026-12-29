using WebChat.Client.Models;

namespace WebChat.Client.Contracts;

public interface IChatSessionService
{
    // The hub is asked whatever session the page holds, for a conversation opened and one a connection
    // coming back found open.
    Task<SessionStart> StartSessionAsync(StoredTopic topic);

    // For whatever acts in a conversation: the hub is asked only when this connection has started it no session.
    Task<SessionStart> EnsureCurrentAsync(StoredTopic topic);

    void ClearSessions();
}

// A hub that refused is live and has answered, which is not the news of one that could not be asked
// (ADR 0004).
public enum SessionStart
{
    Started,
    Refused,
    NotLive
}
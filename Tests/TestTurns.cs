using Domain.DTOs.Channel;

namespace Tests;

// A turn as far as a server keyed by conversation needs one: an agent and a conversation, acting for
// nobody. For a test whose subject is not who is calling but which conversation the call serves.
internal static class TestTurns
{
    public static ConversationContext Of(string conversationId, string agentId = "jonas") =>
        new(agentId, conversationId, "nobody", new ReplyTarget("signalr", conversationId));
}
using Domain.DTOs.Channel;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;
using Xunit;

namespace Tests.Unit.WebChat.Client.Fixtures;

// Every way the conversation on screen (topic-1, agent-1's) is left, by the action that does it.
public static class WaysOfLeaving
{
    public static TheoryData<string> All =>
        ["another conversation", "a new one", "another agent", "the agent gone", "another space", "deleted"];

    public static void LeaveBy(this ScriptedChatClient client, string way)
    {
        switch (way)
        {
            case "another conversation":
                client.Dispatcher.Dispatch(new SelectTopic("topic-2"));
                break;
            case "a new one":
                client.Dispatcher.Dispatch(new CreateNewTopic());
                break;
            case "another agent":
                client.Dispatcher.Dispatch(new SelectAgent("agent-2"));
                break;
            case "the agent gone":
                client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-2", "Agent Two", null)]));
                break;
            case "another space":
                client.Dispatcher.Dispatch(new SelectSpace("hearth"));
                break;
            case "deleted":
                client.Dispatcher.Dispatch(new TopicRemoved("topic-1"));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(way), way, null);
        }
    }
}
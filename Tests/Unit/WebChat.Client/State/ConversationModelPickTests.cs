using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.State;

// The model and effort are each conversation's: picked in one, they are that one's and the next new
// one's, and no other conversation's turns change.
public class ConversationModelPickTests
{
    private static readonly AgentCatalogEntry _agent = new(
        "agent-1", "Agent One", null, "agent/default", "low",
        [new PatchableModel("agent/default", "Default"), new PatchableModel("picked/now", "Picked")],
        AgentConfigPatch.SupportedEfforts);

    [Fact]
    public async Task APickInAnOpenConversation_IsThatConversations_AndTheNextNewOnes()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client);

        client.Dispatcher.Dispatch(new PickModel("agent-1", "topic-1", "picked/now"));

        var pick = new AgentConfigPatch { Model = "picked/now" };
        client.Topics.State.Find("topic-1")!.ConfigPatch.ShouldBe(pick);
        await TestChat.Eventually(() => ConfigCalls(transport).Count == 1);
        ConfigCalls(transport).ShouldBe([("agent-1", 10L, "topic-1", pick)]);
        client.Service<AgentSettingsStore>().State.ByAgent["agent-1"].Model.ShouldBe("picked/now");
    }

    [Fact]
    public async Task APickOfAnEffort_KeepsTheConversationsModel()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client, new AgentConfigPatch { Model = "picked/now" });

        client.Dispatcher.Dispatch(new PickReasoningEffort("agent-1", "topic-1", "high"));

        await TestChat.Eventually(() => ConfigCalls(transport).Count == 1);
        ConfigCalls(transport).Single().Patch
            .ShouldBe(new AgentConfigPatch { Model = "picked/now", ReasoningEffort = "high" });
    }

    // Back on the agent's own, the conversation holds no pick: it follows the agent from then on.
    [Fact]
    public async Task PickingTheAgentsOwn_LeavesTheConversationWithNoPick()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client, new AgentConfigPatch { Model = "picked/now" });

        client.Dispatcher.Dispatch(new PickModel("agent-1", "topic-1", "agent/default"));

        client.Topics.State.Find("topic-1")!.ConfigPatch.ShouldBeNull();
        await TestChat.Eventually(() => ConfigCalls(transport).Count == 1);
        ConfigCalls(transport).Single().Patch.ShouldBeNull();
    }

    [Fact]
    public async Task APickWithNoConversationOpen_IsTheNextNewOnesAlone()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client);
        client.Dispatcher.Dispatch(new SelectTopic(null));

        client.Dispatcher.Dispatch(new PickModel("agent-1", null, "picked/now"));

        client.Service<AgentSettingsStore>().State.ByAgent["agent-1"].Model.ShouldBe("picked/now");
        client.Topics.State.Find("topic-1")!.ConfigPatch.ShouldBeNull();
        await Eventually.Settle();
        ConfigCalls(transport).ShouldBeEmpty();
    }

    // What another conversation was last picked on is not this one's.
    [Fact]
    public async Task AConversationsTurns_RunOnItsOwnPick_NotTheLastOne()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client, new AgentConfigPatch { ReasoningEffort = "max" });
        client.Dispatcher.Dispatch(new SetAgentModel("agent-1", "picked/now"));

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => Sends(transport).Count == 1);
        Sends(transport).Single().ShouldBe(new AgentConfigPatch { ReasoningEffort = "max" });
    }

    [Fact]
    public async Task AConversationWithNoPick_RunsOnTheAgentsOwn()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client);
        client.Dispatcher.Dispatch(new SetAgentModel("agent-1", "picked/now"));

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => Sends(transport).Count == 1);
        Sends(transport).Single().ShouldBeNull();
    }

    [Fact]
    public async Task ANewConversation_IsBegunOnTheLastPick()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client);
        client.Dispatcher.Dispatch(new SelectTopic(null));
        client.Dispatcher.Dispatch(new PickModel("agent-1", null, "picked/now"));

        client.Dispatcher.Dispatch(new SendMessage(null, "hello"));

        var pick = new AgentConfigPatch { Model = "picked/now" };
        await TestChat.Eventually(() => Sends(transport).Count == 1);
        Sends(transport).Single().ShouldBe(pick);
        transport.Calls.Where(c => c.MethodName == "SaveTopic")
            .Select(c => ((TopicMetadata)c.Arguments[0]!).ConfigPatch)
            .ShouldBe([pick]);
    }

    // Refused, the conversation is back on what the hub holds for it, and the person is told why.
    [Fact]
    public async Task ARefusedPick_IsUndone_InTheHubsWords()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Seed(client, new AgentConfigPatch { Model = "picked/now" });
        transport.Answer("SetTopicConfig", _ => throw new HubException(
            $"An unexpected error occurred. HubException: {TopicRefusals.NoSuchConversation}"));

        client.Dispatcher.Dispatch(new PickModel("agent-1", "topic-1", "agent/default"));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Toasts.State.Toasts.Single().Message.ShouldBe(TopicRefusals.NoSuchConversation);
        client.Topics.State.Find("topic-1")!.ConfigPatch.ShouldBe(new AgentConfigPatch { Model = "picked/now" });
    }

    private static IReadOnlyList<(string AgentId, long ChatId, string TopicId, AgentConfigPatch? Patch)> ConfigCalls(
        FakeHubConnection transport) =>
    [
        .. transport.Calls
            .Where(call => call.MethodName == "SetTopicConfig")
            .Select(call => ((string)call.Arguments[0]!, (long)call.Arguments[1]!, (string)call.Arguments[2]!,
                (AgentConfigPatch?)call.Arguments[3]))
    ];

    private static IReadOnlyList<AgentConfigPatch?> Sends(FakeHubConnection transport) =>
    [
        .. transport.Calls
            .Where(call => call.MethodName == "SendMessage")
            .Select(call => (AgentConfigPatch?)call.Arguments[3])
    ];

    private static void Seed(ScriptedChatClient client, AgentConfigPatch? pick = null)
    {
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        client.Dispatcher.Dispatch(new SetAgents([_agent]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([
            StoredTopic.FromMetadata(TestChat.Topic("topic-1") with { OwnerId = "fran", TenantId = "home", ConfigPatch = pick })
        ]));
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
    }
}
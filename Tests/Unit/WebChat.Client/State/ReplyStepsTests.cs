using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

// A conversation is opened on its outline, and what is inside a reply's group is read from the hub as the
// group is opened: a long conversation is nearly all of it, and hardly any of it is ever looked at.
public sealed class ReplyStepsTests
{
    private static readonly TurnStep _outline = new(Tool: new ToolCallStep { CallId = "c1", Name = "look", Outcome = ToolCallOutcome.Done });

    private static readonly TurnStep _whole = new(Tool: _outline.Tool! with { Arguments = "{}", Result = "seen" });

    private static async Task<FakeHubConnection> OpenedAsync(ScriptedChatClient client)
    {
        var transport = await client.ConnectAsync();
        transport.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)
        [
            TestChat.HistoryMessage("m-1", "first") with { EntryId = "e1", Steps = [_outline], StepsOutlined = true },
            TestChat.HistoryMessage("m-2", "second") with { EntryId = "e2", StepsAfter = [_outline], StepsOutlined = true }
        ]);
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(TestChat.Topic("topic-1"))]));
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        await TestChat.Eventually(() => Shown(client).Count == 2);
        return transport;
    }

    private static IReadOnlyList<ChatMessageModel> Shown(ScriptedChatClient client) =>
        client.Messages.State.MessagesByTopic.GetValueOrDefault("topic-1", []);

    private static int Asked(FakeHubConnection transport) => transport.Calls.Count(call => call.MethodName == "GetSteps");

    [Fact]
    public async Task AConversationOpened_IsReadAsItsOutline_AndNothingElseIsAsked()
    {
        await using var client = new ScriptedChatClient();

        var transport = await OpenedAsync(client);

        Shown(client).ShouldAllBe(m => m.StepsOutlined);
        await Eventually.Settle();
        Asked(transport).ShouldBe(0);
        transport.Calls.ShouldNotContain(call => call.MethodName == "GetHistory");
    }

    [Fact]
    public async Task AGroupOpened_HasItsOwnSteps_AndNoOthers()
    {
        await using var client = new ScriptedChatClient();
        var transport = await OpenedAsync(client);
        transport.Answer("GetSteps", (IReadOnlyList<EntrySteps>)[new EntrySteps("e1", [_whole], null)]);

        client.Dispatcher.Dispatch(new StepsWanted("topic-1", ["e1"]));

        await TestChat.Eventually(() => !Shown(client)[0].StepsOutlined);
        Shown(client)[0].Steps.ShouldBe([_whole]);
        Shown(client)[1].ShouldSatisfyAllConditions(m => m.StepsOutlined.ShouldBeTrue(), m => m.StepsUnread.ShouldBeFalse());
        var topic = client.Topics.State.Find("topic-1")!;
        var arguments = transport.Calls.Single(call => call.MethodName == "GetSteps").Arguments;
        arguments.Take(3).ShouldBe([topic.AgentId, topic.ChatId, topic.ThreadId]);
        arguments[3].ShouldBeAssignableTo<IReadOnlyList<string>>()!.ShouldBe(["e1"]);
    }

    // An opened group asks each time it is drawn, which a reply being written under it does many times a second.
    [Fact]
    public async Task StepsOnTheirWay_AreAskedForOnce()
    {
        await using var client = new ScriptedChatClient();
        var transport = await OpenedAsync(client);
        var onItsWay = new TaskCompletionSource<IReadOnlyList<EntrySteps>>();
        transport.Answer("GetSteps", _ => onItsWay.Task);

        client.Dispatcher.Dispatch(new StepsWanted("topic-1", ["e1"]));
        client.Dispatcher.Dispatch(new StepsWanted("topic-1", ["e1"]));
        await TestChat.Eventually(() => Asked(transport) == 1);
        await Eventually.Settle();

        Asked(transport).ShouldBe(1);
        onItsWay.SetResult([new EntrySteps("e1", [_whole], null)]);
        await TestChat.Eventually(() => !Shown(client)[0].StepsOutlined);
    }

    // Refused, or not on the line any more: the group says so rather than wait for good, and asking again
    // is the person's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StepsThatCouldNotBeRead_SaySo_UntilAskedForAgain(bool refused)
    {
        await using var client = new ScriptedChatClient();
        var transport = await OpenedAsync(client);
        transport.Answer("GetSteps", _ => refused
            ? throw new HubException("no")
            : Task.FromResult<IReadOnlyList<EntrySteps>>([]));

        client.Dispatcher.Dispatch(new StepsWanted("topic-1", ["e1"]));
        await TestChat.Eventually(() => Shown(client)[0].StepsUnread);
        Shown(client)[0].StepsOutlined.ShouldBeTrue();

        var onItsWay = new TaskCompletionSource<IReadOnlyList<EntrySteps>>();
        transport.Answer("GetSteps", _ => onItsWay.Task);
        client.Dispatcher.Dispatch(new StepsWanted("topic-1", ["e1"]));
        Shown(client)[0].StepsUnread.ShouldBeFalse();
        onItsWay.SetResult([new EntrySteps("e1", [_whole], null)]);
        await TestChat.Eventually(() => !Shown(client)[0].StepsOutlined);
        Shown(client)[0].StepsUnread.ShouldBeFalse();
    }
}
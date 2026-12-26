using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.VoiceMode;
using static Tests.Unit.WebChat.Client.VoiceMode.SpokenChat;

namespace Tests.Unit.WebChat.Client.VoiceMode;

// Words meant for one conversation are never heard into another, however the first was left.
public sealed class VoiceModeLeavingTests
{
    [Theory]
    [MemberData(nameof(WaysOfLeaving.All), MemberType = typeof(WaysOfLeaving))]
    public async Task LeavingTheConversation_EndsVoiceMode(string way)
    {
        await using var client = await StartAsync();
        await ListeningAsync(client);

        client.LeaveBy(way);

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        client.Voice.Calls.Last().ShouldBe("close");
    }

    // The permission prompt can be up for as long as the person likes, and the page works meanwhile.
    [Theory]
    [MemberData(nameof(WaysOfLeaving.All), MemberType = typeof(WaysOfLeaving))]
    public async Task LeavingTheConversation_WhileVoiceModeStarts_NeverListensInTheNextOne(string way)
    {
        await using var client = await StartAsync();
        client.Voice.Opening = new TaskCompletionSource();
        client.Dispatcher.Dispatch(new ToggleVoiceMode());
        await TestChat.Eventually(() => client.Voice.Calls.Contains("open"));

        client.LeaveBy(way);
        client.Voice.Opening.SetResult();

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        await Eventually.Settle();
        client.Voice.Listens.ShouldBe(0);
    }

    // Nothing of it exists yet, and its first words would still go to another agent, or into another space.
    [Theory]
    [InlineData("another agent")]
    [InlineData("the agent gone")]
    [InlineData("another space")]
    public async Task LeavingAConversationNotYetBegun_EndsVoiceMode(string way)
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new CreateNewTopic());
        await ListeningAsync(client);

        client.LeaveBy(way);

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
    }

    // Its start takes as long as the hub does, renewals and all, and the person may be elsewhere by then. Opened
    // over what they went on to, it took the voice mode turned on there with it, into another agent's conversation.
    [Theory]
    [InlineData("another agent")]
    [InlineData("another space")]
    [InlineData("another conversation")]
    public async Task AConversationThatStartsOnceItsPersonHasGoneOn_IsNotOpenedOverWhatTheyWentTo(string way)
    {
        await using var client = await StartAsync();
        var started = new TaskCompletionSource<bool>();
        client.Transport.Answer("StartSession", _ => started.Task);
        client.Dispatcher.Dispatch(new CreateNewTopic());
        client.Dispatcher.Dispatch(new SendMessage(null, "apunta leche", []));
        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "StartSession"));
        client.LeaveBy(way);
        await ListeningAsync(client);
        var onScreen = client.Topics.State.SelectedTopicId;

        started.SetResult(true);

        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "SendMessage"));
        client.Topics.State.SelectedTopicId.ShouldBe(onScreen);
        Phase(client).ShouldBe(VoiceModePhase.Listening);
        client.Topics.State.Topics.Any(t => t.Name == "apunta leche").ShouldBe(way != "another space");
    }

    // Held while the connection comes back, they are still said to whom they were written.
    [Fact]
    public async Task WordsHeldForAConnection_StartAConversationWithTheAgentTheyWereWrittenTo()
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new CreateNewTopic());
        var back = new TaskCompletionSource();
        var ordinary = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var connection = ordinary();
            connection.StartBehavior = _ => back.Task;
            return connection;
        };
        client.GoNotLive();
        client.Dispatcher.Dispatch(new ConnectionReconnecting());
        client.Dispatcher.Dispatch(new SendMessage(null, "apunta leche", []));

        client.LeaveBy("another agent");
        back.SetResult();

        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "StartSession"));
        client.Transport.Calls.First(c => c.MethodName == "StartSession").Arguments[0].ShouldBe("agent-1");
    }

    // The conversation the first turn makes is not there until the hub saved it. One opened meanwhile is not it.
    [Fact]
    public async Task AnotherConversationOpened_WhileTheFirstTurnStartsItsOwn_EndsVoiceMode()
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new CreateNewTopic());
        client.Transport.Answer("StartSession", _ => new TaskCompletionSource<bool>().Task);
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("apunta leche");

        client.Dispatcher.Dispatch(new SelectTopic("topic-2"));

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
    }
}
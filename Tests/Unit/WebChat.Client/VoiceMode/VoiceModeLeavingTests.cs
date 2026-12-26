using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State.Effects;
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
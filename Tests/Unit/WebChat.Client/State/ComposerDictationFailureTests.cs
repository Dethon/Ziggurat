using Domain.DTOs.Channel;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Components;
using WebChat.Client.Models;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

// Every way a dictation can end badly, answered in plain words rather than by nothing happening.
public sealed class ComposerDictationFailureTests
{
    [Fact]
    public async Task ARefusedPermission_ShowsARefusalAndStopsTheControlTryingForTheSession()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(
            new DictationUnavailable("I cannot use the microphone here: permission was refused."));

        var dictation = client.Composer.State.Dictation;
        dictation.Unavailable.ShouldBeTrue();
        dictation.Refusal.ShouldNotBeNull().ShouldContain("permission was refused");
        dictation.Status.ShouldBe(DictationStatus.Idle);
    }

    [Fact]
    public async Task AFailedTranscription_ShowsTheRefusalAndLandsNoPartialText()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationStarted());
        client.Dispatcher.Dispatch(new DictationEnded());
        client.Dispatcher.Dispatch(new DictationFailed("I could not turn that recording into words."));

        var dictation = client.Composer.State.Dictation;
        dictation.Status.ShouldBe(DictationStatus.Idle);
        dictation.Refusal.ShouldNotBeNull();
        dictation.Transcript.ShouldBeNull();
        // A failure is about this recording, not about the microphone: the control keeps working.
        dictation.Unavailable.ShouldBeFalse();
    }

    // The refusal is about a recording that no longer exists, so the next one clears it rather
    // than leaving a stale complaint over a live microphone.
    [Fact]
    public async Task StartingAgain_ClearsTheLastRefusal()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationFailed("boom"));
        client.Dispatcher.Dispatch(new DictationStarted());

        client.Composer.State.Dictation.Refusal.ShouldBeNull();
    }

    // The same notion of busy an upload in flight already had: the half-message the transcript was
    // meant to complete must not be able to go out without it.
    [Fact]
    public void WhileATranscriptIsInFlight_SendIsUnavailable()
    {
        ChatInputLogic.CanSend(
            disabled: false, inputText: "half a thought",
            readyAttachments: 0, uploadInFlight: true).ShouldBeFalse();

        ChatInputLogic.CanSend(
            disabled: false, inputText: "half a thought",
            readyAttachments: 0, uploadInFlight: false).ShouldBeTrue();
    }

    // Words meant for one conversation must never surface in another.
    [Theory]
    [MemberData(nameof(WaysOfLeaving.All), MemberType = typeof(WaysOfLeaving))]
    public async Task LeavingTheConversationMidDictation_StopsTheMicrophone(string way)
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationLatched());
        client.LeaveBy(way);

        await TestChat.Eventually(() => client.Dictation.Discards == 1);
    }

    // Over, and its words on their way back: they would land in the composer of whatever is on screen by then.
    [Theory]
    [MemberData(nameof(WaysOfLeaving.All), MemberType = typeof(WaysOfLeaving))]
    public async Task LeavingTheConversation_WhileItsWordsAreOnTheirWay_ThrowsThemAway(string way)
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new DictationLatched());
        client.Dispatcher.Dispatch(new DictationEnded());

        client.LeaveBy(way);

        await TestChat.Eventually(() => client.Dictation.Discards == 1);
    }

    // A file picked while the words are being said starts the conversation they are meant for.
    [Fact]
    public async Task TheConversationStartedByAFileMidDictation_IsTheOneTheWordsAreFor()
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new CreateNewTopic());
        client.Dispatcher.Dispatch(new DictationLatched());

        (await client.Service<NewConversation>().StartWithFileAsync("notes.txt", client.Service<OpenConversation>().Shown))
            .ShouldBeOfType<ConversationStart.Started>();

        await Eventually.Settle();
        client.Dictation.Discards.ShouldBe(0);
    }

    [Fact]
    public async Task SwitchingTopicWithNoDictationRunning_AsksTheMicrophoneNothing()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new SelectTopic("topic-2"));

        await Task.Delay(50);
        client.Dictation.Discards.ShouldBe(0);
    }

    // The latched dictation's two buttons: one throws the recording away with no confirmation, the
    // other ends it and fills the composer. Neither of them sends.
    [Fact]
    public async Task TheTrashButton_ThrowsTheRecordingAway()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationLatched());
        client.Dispatcher.Dispatch(new DiscardDictation());

        await TestChat.Eventually(() => client.Dictation.Discards == 1);
        client.Dictation.Stops.ShouldBe(0);
    }

    [Fact]
    public async Task TheStopButton_EndsTheDictationAndSendsNothing()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationLatched());
        client.Dispatcher.Dispatch(new StopDictation());

        await TestChat.Eventually(() => client.Dictation.Stops == 1);
        client.Transport.Calls.ShouldNotContain(call => call.MethodName == "SendMessage");
    }

    private static async Task<ScriptedChatClient> StartAsync()
    {
        var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents(
            [new AgentCatalogEntry("agent-1", "Agent One", null), new AgentCatalogEntry("agent-2", "Agent Two", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new AddTopic(new StoredTopic
        {
            TopicId = "topic-1",
            ChatId = 7,
            ThreadId = 42,
            AgentId = "agent-1",
            Name = "Chat",
            CreatedAt = DateTime.UtcNow
        }));
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        return client;
    }
}
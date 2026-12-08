using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.VoiceMode;

namespace Tests.Unit.WebChat.Client.VoiceMode;

// Voice mode behaves like a satellite for the conversation on screen: it listens, sends what it
// heard as the person's turn, says the reply as it is written, and listens again. The browser owns
// the microphone and the speaker; everything here is the loop's decisions.
public sealed class VoiceModeEffectTests
{
    private static readonly VoiceModeOptions _options = new(
        MaxTurns: 2, PlaybackTailMs: 400, FirstSegmentMinChars: 20, SegmentMinChars: 60, ReplyTimeoutMs: 120_000);

    [Fact]
    public async Task TurningItOn_OpensTheMicrophone_AndListensWithTheAwakeCue()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new ToggleVoiceMode());

        await TestChat.Eventually(() => client.Voice.Listens == 1);
        client.Voice.Calls.ShouldBe(
        [
            "open",
            "listen awake ws://localhost/api/voice-mode/listen?space=default&ticket=dictation-ticket-1"
        ]);
        Phase(client).ShouldBe(VoiceModePhase.Listening);
    }

    [Fact]
    public async Task ABrowserThatCannotOpenTheMicrophone_SaysWhy_AndStaysOff()
    {
        await using var client = await StartAsync();
        client.Voice.Unavailable = "The microphone is blocked for this site.";

        client.Dispatcher.Dispatch(new ToggleVoiceMode());

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Any(t => t.Message.Contains("blocked")));
        Phase(client).ShouldBe(VoiceModePhase.Off);
        client.Voice.Listens.ShouldBe(0);
    }

    [Fact]
    public async Task WhatWasHeard_IsSentAsASpokenTurn_InTheOpenConversation()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);

        client.Service<VoiceModeEffect>().SpeechEnded();
        Phase(client).ShouldBe(VoiceModePhase.Thinking);
        client.Service<VoiceModeEffect>().Heard("enciende la luz");

        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "SendSpoken"));
        var sent = client.Transport.Calls.Single(c => c.MethodName == "SendSpoken");
        sent.Arguments[0].ShouldBe("topic-1");
        sent.Arguments[1].ShouldBe("enciende la luz");
        client.Transport.Calls.ShouldNotContain(c => c.MethodName == "SendMessage");
        Phase(client).ShouldBe(VoiceModePhase.Thinking);
        reply.Release();
    }

    [Fact]
    public async Task TheReply_IsSaidInRunsAsItIsWritten_ThenTheMicrophoneOpensForAFollowUp()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("qué tiempo hará");

        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = "Mañana lloverá por la tarde. " });
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = "Lleva paraguas" });
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        Phase(client).ShouldBe(VoiceModePhase.Speaking);
        client.Voice.Calls.ShouldContain(
            "say http://localhost/api/voice-mode/speech?space=default dictation-ticket-1 Mañana lloverá por la tarde.");
        client.Voice.Calls.ShouldNotContain("finish");

        reply.Release();
        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe(["Mañana lloverá por la tarde.", "Lleva paraguas"]);
        client.Voice.Listens.ShouldBe(1);

        // The browser says the last run has drained; the echo tail passes; the window opens.
        client.Service<VoiceModeEffect>().Said();
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(_options.PlaybackTailMs));
        await TestChat.Eventually(() => client.Voice.Listens == 2);
        client.Voice.Calls.Last().ShouldStartWith("listen follow-up ws://localhost/api/voice-mode/listen");
        Phase(client).ShouldBe(VoiceModePhase.Listening);
    }

    // Reasoning and tool steps are drawn, never said.
    [Fact]
    public async Task OnlyTheRepliesWords_AreSaid()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("qué tiempo hará");

        reply.Write(new ChatStreamMessage { MessageId = "m1", Reasoning = "The user wants the forecast for tomorrow. I should look." });
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = "Sol." });
        reply.Release();

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe(["Sol."]);
    }

    [Fact]
    public async Task AWindowNobodySpeaksInto_EndsTheConversationWithTheDoneCue()
    {
        await using var client = await StartAsync();
        await ListeningAsync(client);

        client.Service<VoiceModeEffect>().HeardNothing();

        await TestChat.Eventually(() => client.Voice.Calls.Contains("close done"));
        Phase(client).ShouldBe(VoiceModePhase.Off);
    }

    // As a satellite: a turn nothing was said to has no follow-up to wait for.
    [Fact]
    public async Task AReplyWithNoWords_EndsTheConversation()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("hola");
        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "SendSpoken"));

        reply.Release();
        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Service<VoiceModeEffect>().Said();

        await TestChat.Eventually(() => client.Voice.Calls.Contains("close done"));
        client.Voice.Listens.ShouldBe(1);
    }

    [Fact]
    public async Task TheConversation_EndsAfterTheMostFollowUpsItMayHave()
    {
        await using var client = await StartAsync();
        await ListeningAsync(client);

        foreach (var turn in Enumerable.Range(1, _options.MaxTurns + 1))
        {
            var reply = new GatedChatStream { Opening = new ChatStreamMessage { MessageId = $"m{turn}", Content = "Hecho." } };
            client.Transport.Answer("SendSpoken", _ => reply.Chunks());
            client.Service<VoiceModeEffect>().Heard($"turno {turn}");
            await TestChat.Eventually(() => client.Transport.Calls.Count(c => c.MethodName == "SendSpoken") == turn);
            reply.Release();
            await TestChat.Eventually(() => client.Voice.Calls.Count(c => c == "finish") == turn);
            client.Service<VoiceModeEffect>().Said();
            if (turn <= _options.MaxTurns)
            {
                await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(_options.PlaybackTailMs), previously: turn - 1);
                await TestChat.Eventually(() => client.Voice.Listens == turn + 1);
            }
        }

        await TestChat.Eventually(() => client.Voice.Calls.Contains("close done"));
        client.Voice.Listens.ShouldBe(_options.MaxTurns + 1);
    }

    [Fact]
    public async Task PressingTheButtonAgain_EndsItAtOnce()
    {
        await using var client = await StartAsync();
        await ListeningAsync(client);

        client.Dispatcher.Dispatch(new ToggleVoiceMode());

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        client.Voice.Calls.Last().ShouldStartWith("close");
    }

    // Words meant for one conversation must never be heard into another.
    [Fact]
    public async Task LeavingTheConversation_EndsIt()
    {
        await using var client = await StartAsync();
        await ListeningAsync(client);

        client.Dispatcher.Dispatch(new SelectTopic(null));

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        client.Voice.Calls.Last().ShouldBe("close");
    }

    // With no conversation open the first turn starts one, as typing does, and voice mode goes with it.
    [Fact]
    public async Task WithNoConversationOpen_TheFirstTurnStartsOne_AndVoiceModeStaysWithIt()
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new SelectTopic(null));
        client.Transport.Answer("SaveTopic", (object?)null);
        var reply = new GatedChatStream { Opening = new ChatStreamMessage { MessageId = "m1", Content = "Hecho." } };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);

        client.Service<VoiceModeEffect>().Heard("apunta leche");

        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "SendSpoken"));
        reply.Release();
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        client.Topics.State.SelectedTopicId.ShouldNotBeNull();
        Phase(client).ShouldBe(VoiceModePhase.Speaking);
    }

    [Fact]
    public async Task AListenThatFails_SaysWhy_AndEndsIt()
    {
        await using var client = await StartAsync();
        await ListeningAsync(client);

        client.Service<VoiceModeEffect>().Failed("I could not turn that into words.");

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        client.Toasts.State.Toasts.ShouldContain(t => t.Message == "I could not turn that into words.");
        client.Voice.Calls.Last().ShouldBe("close");
    }

    // A reply that never comes must not leave the page waiting on it for ever.
    [Fact]
    public async Task ATurnNobodyAnswers_IsGivenUpOn()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("hola");

        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(_options.ReplyTimeoutMs));

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        reply.Release();
    }

    // A fast reply to a new conversation's first message is over before the page's stream of it
    // opens, and is drawn whole with nothing streamed (StreamingService.ShowWhatTheHolderMissesAsync).
    [Fact]
    public async Task AReplyReadWholeOffTheSendsWire_IsSaid_AndFollowedUp()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("hola");
        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "SendSpoken"));

        client.Dispatcher.Dispatch(new ReplyReadOffTheSendsWire(
            "topic-1", [new ChatMessageModel { Role = "assistant", Content = "Hola. ¿En qué te ayudo?" }]));

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe(["Hola. ¿En qué te ayudo?"]);
        client.Service<VoiceModeEffect>().Said();
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(_options.PlaybackTailMs));
        await TestChat.Eventually(() => client.Voice.Listens == 2);
        reply.Release();
    }

    // The stream that held the conversation can end, having read nothing, before the send's own
    // wire says what the reply was: an empty ending is not the reply's while that wire is owed.
    [Fact]
    public async Task AReplyReadWholeAfterTheHoldersEmptyEnding_IsStillSaid()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("hola");
        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "SendSpoken"));

        client.Dispatcher.Dispatch(new SendReadsItsOwnWire("topic-1"));
        client.Dispatcher.Dispatch(new StreamCompleted("topic-1"));
        await Eventually.Settle();
        client.Voice.Calls.ShouldNotContain("finish");
        client.Dispatcher.Dispatch(new ReplyReadOffTheSendsWire(
            "topic-1", [new ChatMessageModel { Role = "assistant", Content = "Hola. ¿En qué te ayudo?" }]));

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe(["Hola. ¿En qué te ayudo?"]);
        Phase(client).ShouldBe(VoiceModePhase.Speaking);
        reply.Release();
    }

    // Somebody else's turn began while the person was speaking: theirs waits behind it as a typed
    // message would, and a conversation that cannot be answered in turn is not spoken.
    [Fact]
    public async Task WordsHeardWhileAnotherReplyIsWritten_AreSentAsTyped_AndTheConversationEnds()
    {
        await using var client = await StartAsync();
        await ListeningAsync(client);
        client.Dispatcher.Dispatch(new StreamStarted("topic-1"));

        client.Service<VoiceModeEffect>().Heard("y mañana");

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        client.Voice.Calls.Last().ShouldBe("close done");
        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName is "EnqueueMessage" or "SendMessage"));
        client.Transport.Calls.ShouldNotContain(c => c.MethodName == "SendSpoken");
    }

    // The same reply reaches the page twice when the stream that held the conversation did read it.
    [Fact]
    public async Task AReplyAlreadyBeingSaidAsItIsWritten_IsNotSaidAgainWhole()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("hola");
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = "Hola. ¿En qué te ayudo hoy? " });
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);

        client.Dispatcher.Dispatch(new ReplyReadOffTheSendsWire(
            "topic-1", [new ChatMessageModel { Role = "assistant", Content = "Hola. ¿En qué te ayudo hoy? " }]));
        await Eventually.Settle();

        client.Voice.Said.Count.ShouldBe(1);
        client.Voice.Calls.ShouldNotContain("finish");
        reply.Release();
    }

    // The wait is for a turn nobody answers, not for a long answer.
    [Fact]
    public async Task AReplyThatHasBegun_IsNotGivenUpOn()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("cuéntame un cuento");
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = "Había una vez un zigurat muy alto. " });
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);

        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(_options.ReplyTimeoutMs));
        await Eventually.Settle();

        Phase(client).ShouldBe(VoiceModePhase.Speaking);
        reply.Release();
    }

    // Its turn would wait behind that reply, and the reply said would be the wrong one.
    [Fact]
    public async Task WhileAReplyIsBeingWritten_VoiceModeDoesNotStart()
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new StreamStarted("topic-1"));

        client.Dispatcher.Dispatch(new ToggleVoiceMode());

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        Phase(client).ShouldBe(VoiceModePhase.Off);
        client.Voice.Calls.ShouldBeEmpty();
    }

    // The send says what went wrong itself; voice mode must not sit waiting for a reply to it.
    [Fact]
    public async Task ATurnThatCouldNotBeSent_EndsIt()
    {
        await using var client = await StartAsync();
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("hola");

        client.Dispatcher.Dispatch(new ShowError("That did not go through."));

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        client.Voice.Calls.Last().ShouldBe("close");
        reply.Release();
    }

    [Fact]
    public async Task OffAndOnAgainWhileTheMicrophoneIsAskedFor_ListensOnce()
    {
        await using var client = await StartAsync();
        client.Voice.Opening = new TaskCompletionSource();
        client.Dispatcher.Dispatch(new ToggleVoiceMode());
        await TestChat.Eventually(() => client.Voice.Calls.Contains("open"));
        client.Dispatcher.Dispatch(new ToggleVoiceMode());
        client.Dispatcher.Dispatch(new ToggleVoiceMode());
        await TestChat.Eventually(() => client.Voice.Calls.Count(c => c == "open") == 2);

        client.Voice.Opening.SetResult();

        await TestChat.Eventually(() => client.Voice.Listens >= 1);
        await Eventually.Settle();
        client.Voice.Listens.ShouldBe(1);
        Phase(client).ShouldBe(VoiceModePhase.Listening);
    }

    // As a satellite asks: the question aloud, then a window for the answer. The card is still
    // on screen and still works.
    [Theory]
    [InlineData("sí, claro", ToolApprovalResult.Approved)]
    [InlineData("no", ToolApprovalResult.Rejected)]
    public async Task AnApprovalAskedDuringASpokenTurn_IsAskedAloud_AndTheSpokenAnswerSettlesIt(
        string answer, ToolApprovalResult expected)
    {
        await using var client = await StartAsync();
        var reply = await AskedForApprovalAsync(client);

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe(["¿Apruebas turn_off? Di sí o no."]);
        client.Voice.Listens.ShouldBe(1);

        await SaidAsync(client);
        await TestChat.Eventually(() => client.Voice.Listens == 2);
        client.Voice.Calls.Last().ShouldStartWith("listen follow-up ");
        client.Service<VoiceModeEffect>().Heard(answer);

        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "RespondToApprovalAsync"));
        var responded = client.Transport.Calls.Single(c => c.MethodName == "RespondToApprovalAsync");
        responded.Arguments.ShouldBe(["approval-1", expected]);
        client.Transport.Calls.Count(c => c.MethodName == "SendSpoken").ShouldBe(1);
        Phase(client).ShouldBe(VoiceModePhase.Thinking);
        reply.Release();
    }

    // Nothing is approved on a guess: asked once more, then left to the card.
    [Fact]
    public async Task AnAnswerNotUnderstoodTwice_LeavesTheApprovalToTheCard()
    {
        await using var client = await StartAsync();
        var reply = await AskedForApprovalAsync(client);
        var voice = client.Service<VoiceModeEffect>();

        await SaidAsync(client);
        await TestChat.Eventually(() => client.Voice.Listens == 2);
        voice.Heard("la de la cocina");
        await TestChat.Eventually(() => client.Voice.Said.Count == 2);
        client.Voice.Said[1].ShouldBe("No entendí. ¿Apruebas turn_off? Di sí o no.");
        await SaidAsync(client);
        await TestChat.Eventually(() => client.Voice.Listens == 3);
        voice.HeardNothing();

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Thinking);
        await Eventually.Settle();
        client.Voice.Said.Count.ShouldBe(2);
        client.Transport.Calls.ShouldNotContain(c => c.MethodName == "RespondToApprovalAsync");
        client.Approvals.State.Pending.ShouldHaveSingleItem();
        reply.Release();
    }

    [Fact]
    public async Task AnApprovalSettledOnTheCard_StopsListeningForItsAnswer()
    {
        await using var client = await StartAsync();
        var reply = await AskedForApprovalAsync(client);
        await SaidAsync(client);
        await TestChat.Eventually(() => client.Voice.Listens == 2);

        client.Dispatcher.Dispatch(new ClearApproval("approval-1"));

        await TestChat.Eventually(() => client.Voice.Calls.Last() == "stop-listening");
        Phase(client).ShouldBe(VoiceModePhase.Thinking);
        reply.Release();
    }

    // The question has left the speaker, and the room has stopped ringing with it: its last words
    // are "sí o no", which the microphone must not hear as the answer.
    private static async Task SaidAsync(ScriptedChatClient client)
    {
        client.Service<VoiceModeEffect>().Said();
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(_options.PlaybackTailMs));
    }

    private static async Task<GatedChatStream> AskedForApprovalAsync(ScriptedChatClient client)
    {
        var reply = new GatedChatStream { Opening = null };
        client.Transport.Answer("SendSpoken", _ => reply.Chunks());
        client.Transport.Answer("RespondToApprovalAsync", true);
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard("apaga la luz");
        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "SendSpoken"));
        client.Dispatcher.Dispatch(new ShowApproval("topic-1", new ToolApprovalRequestMessage(
            "approval-1", [new ToolApprovalRequest(null, "mcp__home__turn_off", new Dictionary<string, object?>())])));
        return reply;
    }

    private static VoiceModePhase Phase(ScriptedChatClient client) => client.Service<VoiceModeStore>().State.Phase;

    private static async Task ListeningAsync(ScriptedChatClient client)
    {
        client.Dispatcher.Dispatch(new ToggleVoiceMode());
        await TestChat.Eventually(() => client.Voice.Listens == 1);
    }

    private static async Task<ScriptedChatClient> StartAsync()
    {
        var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetVoiceModeOptions", _options);
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(TestChat.Topic("topic-1"))]));
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        client.Dispatcher.Dispatch(new global::WebChat.Client.State.Messages.MessagesLoaded("topic-1", []));
        return client;
    }
}
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

// A dictation is one run of the microphone that ends as words. The browser owns the microphone,
// the encoder and the gesture; everything here is what the client does with what the browser
// reports back — which control the composer offers, and where the words land.
public sealed class ComposerDictationTests
{
    [Fact]
    public void WithNothingTypedAndNothingAttached_TheRightHandControlIsTheMicrophone()
    {
        ComposerSelectors.SendControl(text: "", readyAttachments: 0, DictationStatus.Idle, speech: true)
            .ShouldBe(SendControl.Microphone);
    }

    // A photo with no caption is a normal thing to send, so a ready attachment is enough to make
    // the control the one that sends it.
    [Fact]
    public void WithAFileAttachedAndNothingTyped_TheControlIsSend()
    {
        ComposerSelectors.SendControl(text: "  ", readyAttachments: 1, DictationStatus.Idle, speech: true)
            .ShouldBe(SendControl.Send);
    }

    // A message sent while the reply runs is queued, so Send stays what it would be; Stop sits beside
    // it rather than in its place, so sending and stopping never compete for one button.
    [Theory]
    [InlineData("next thought", 0, DictationStatus.Idle, SendControl.Send)]
    public void WhileTheReplyRuns_StopSitsBesideTheControlItWouldBeOtherwise(
        string text, int ready, DictationStatus dictation, SendControl expected)
    {
        ComposerSelectors.Controls(isStreaming: true, text, ready, dictation, speech: true)
            .ShouldBe(new ComposerControls(expected, Stop: true));
    }

    [Fact]
    public void WithNoReplyRunning_ThereIsNoStop()
    {
        ComposerSelectors.Controls(isStreaming: false, "hola", 0, DictationStatus.Idle, speech: true)
            .ShouldBe(new ComposerControls(SendControl.Send, Stop: false));
    }

    // An open microphone holds the spot even against text: the strip is what is on screen, and the
    // control must not change under the finger holding it.
    [Theory]
    [InlineData(DictationStatus.Recording)]
    [InlineData(DictationStatus.Latched)]
    public void WhileTheMicrophoneIsOpen_TheControlStaysTheMicrophone(DictationStatus dictation)
    {
        ComposerSelectors.SendControl(text: "half typed", readyAttachments: 1, dictation, speech: true)
            .ShouldBe(SendControl.Microphone);
    }

    // Once the recording is over the composer is ordinary again: the words that are already in it
    // are what the control is for.
    [Fact]
    public void WhileTheTranscriptIsStillComing_TextInTheBoxMakesTheControlSendAgain()
    {
        ComposerSelectors.SendControl(
                text: "half typed", readyAttachments: 0, DictationStatus.Transcribing, speech: true)
            .ShouldBe(SendControl.Send);
    }

    [Fact]
    public void TheTranscript_IsAppendedToWhatWasAlreadyTyped()
    {
        ComposerSelectors.Append("half a thought", "and the rest of it")
            .ShouldBe("half a thought and the rest of it");
    }

    [Fact]
    public void TheTranscript_IsTheWholeComposerWhenNothingWasTyped()
    {
        ComposerSelectors.Append("", "the whole thought").ShouldBe("the whole thought");
        ComposerSelectors.Append("   ", "the whole thought").ShouldBe("the whole thought");
    }

    [Fact]
    public async Task HoldingTheMicrophone_PutsTheComposerIntoRecording()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationStarted());

        client.Composer.State.Dictation.Status.ShouldBe(DictationStatus.Recording);
    }

    [Fact]
    public async Task Releasing_LeavesTheComposerTranscribingUntilTheWordsArrive()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationStarted());
        client.Dispatcher.Dispatch(new DictationEnded());

        client.Composer.State.Dictation.Status.ShouldBe(DictationStatus.Transcribing);

        client.Dispatcher.Dispatch(new DictationTranscribed("pon el temporizador"));

        client.Composer.State.Dictation.Status.ShouldBe(DictationStatus.Idle);
        client.Composer.State.Dictation.Transcript!.Text.ShouldBe("pon el temporizador");
    }

    // Two dictations of the same words are two events: the composer has to take the second one
    // as well, so the transcript carries a stamp rather than only its text.
    [Fact]
    public async Task TheSameWordsDictatedTwice_ArriveTwice()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationTranscribed("otra vez"));
        var first = client.Composer.State.Dictation.Transcript!;

        client.Dispatcher.Dispatch(new DictationTranscribed("otra vez"));
        var second = client.Composer.State.Dictation.Transcript!;

        second.ShouldNotBe(first);
        second.Text.ShouldBe("otra vez");
    }

    // Words handed over from elsewhere are not words the microphone heard: they take a slot of their own,
    // and what was dictated stays what was dictated.
    [Fact]
    public async Task WordsHandedToTheComposer_LeaveTheDictationsTranscriptAlone()
    {
        await using var client = await StartAsync();

        client.Dispatcher.Dispatch(new DictationTranscribed("lo dictado"));
        client.Dispatcher.Dispatch(new OfferComposerText("topic-1", "lo ofrecido"));

        client.Composer.State.Dictation.Transcript!.Text.ShouldBe("lo dictado");
        client.Composer.State.Handed.ShouldNotBeNull().Placement.ShouldBe(TextPlacement.After);

        client.Dispatcher.Dispatch(new ReturnToComposer("topic-1", [new ReturnedMessage("q1", "lo devuelto", [], null)]));

        client.Composer.State.Dictation.Transcript!.Text.ShouldBe("lo dictado");
        client.Composer.State.Handed.ShouldNotBeNull().Text.ShouldBe("lo devuelto");
        client.Composer.State.Handed.Placement.ShouldBe(TextPlacement.Before);
    }

    // Once in the box they are the person's to change: a composer drawn anew must not put them in again.
    [Fact]
    public async Task WordsTakenByTheComposer_AreHandedToNobodyAgain()
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new DictationTranscribed("lo dictado"));
        client.Dispatcher.Dispatch(new OfferComposerText("topic-1", "lo ofrecido"));
        var later = client.Composer.State.Handed!.Stamp + 1;

        client.Dispatcher.Dispatch(new ComposerTookWords(later));
        client.Composer.State.Handed.ShouldNotBeNull();

        client.Dispatcher.Dispatch(new ComposerTookWords(client.Composer.State.Handed.Stamp));
        client.Dispatcher.Dispatch(new ComposerTookWords(client.Composer.State.Dictation.Transcript!.Stamp));

        client.Composer.State.Handed.ShouldBeNull();
        client.Composer.State.Dictation.Transcript.ShouldBeNull();
    }

    // The microphone is one, and a side chat's composer has it too: whatever comes of a press is that composer's.
    [Fact]
    public async Task PressedInASideChatsComposer_TheDictationIsThatOnes()
    {
        await using var client = await StartAsync();
        var dictation = client.Service<DictationEffect>();

        dictation.Pressed("side-1");
        dictation.Started();
        (client.Composer.State.Dictation.SideChatId, client.Composer.State.Dictation.Status)
            .ShouldBe(("side-1", DictationStatus.Recording));
        client.Composer.State.Dictation.In(null).Status.ShouldBe(DictationStatus.Idle);
        client.Composer.State.Dictation.In("side-1").Status.ShouldBe(DictationStatus.Recording);

        dictation.Transcribed("de lado");
        client.Composer.State.Dictation.In(null).Transcript.ShouldBeNull();
        client.Composer.State.Dictation.In("side-1").Transcript!.Text.ShouldBe("de lado");

        dictation.Pressed(null);
        client.Composer.State.Dictation.SideChatId.ShouldBeNull();
    }

    // Words said for a side chat that is off the screen have no composer to land in.
    [Theory]
    [InlineData("side-1", 1)]
    [InlineData(null, 0)]
    public async Task TheSideChatClosed_DiscardsTheDictationThatWasItsOwn(string? pressedIn, int discarded)
    {
        await using var client = await StartAsync();
        client.Dispatcher.Dispatch(new AddTopic(StoredTopic.FromMetadata(TestChat.SideChat("side-1", "topic-1"))));
        client.Dispatcher.Dispatch(new OpenSideChat("topic-1", "side-1"));
        var dictation = client.Service<DictationEffect>();
        dictation.Pressed(pressedIn);
        dictation.Started();

        client.Dispatcher.Dispatch(new CloseSideChat("topic-1"));

        client.Dictation.Discards.ShouldBe(discarded);
    }

    // The browser mints the ticket and posts the audio; the ticket is minted here because only
    // the live connection can, and the URL is the one the upload store already resolves to.
    [Fact]
    public async Task TheBrowserAsksForATicket_AndGetsOneScopedToTheSpace()
    {
        await using var client = await StartAsync();

        var upload = await client.Service<DictationEffect>().MintTicketAsync();

        upload.ShouldNotBeNull();
        upload.Token.ShouldBe("dictation-ticket-1");
        // The rules ride with it, from the same live call.
        upload.MaxMs.ShouldBe(120_000);
        upload.MinMs.ShouldBe(400);
        upload.Url.ShouldContain("/api/dictation");
        upload.Url.ShouldContain("space=default");
    }

    // The ticket is asked for as the press lands, and the recording goes on whatever the connection does:
    // asked for while it was coming back, it is asked for again once it is back, so the words are not lost
    // to a reconnect that was over long before the person let go.
    [Fact]
    public async Task ATicketAskedForWhileTheConnectionComesBack_IsMintedOnceItIsBack()
    {
        await using var client = await StartAsync();
        client.GoNotLive();
        client.Dispatcher.Dispatch(new ConnectionReconnecting());

        var minting = client.Service<DictationEffect>().MintTicketAsync();
        await client.Clock.WaitUntilArmedAsync(AskAcrossRenewal.LiveAgainWithin);
        client.GoLive();
        client.Dispatcher.Dispatch(new ConnectionReconnected());

        (await minting).ShouldNotBeNull().Token.ShouldBe("dictation-ticket-1");
    }

    // A connection that does not come back hands the browser no ticket, in the time a person waits on words,
    // and the browser says it could not reach the server: recording through the gap was fine, the failure is
    // the ordinary one.
    [Fact]
    public async Task ATicketAskedForWhileTheConnectionNeverComesBack_IsGivenUpOn()
    {
        await using var client = await StartAsync();
        client.GoNotLive();
        client.Dispatcher.Dispatch(new ConnectionReconnecting());

        var minting = client.Service<DictationEffect>().MintTicketAsync();
        await client.Clock.AdvancePastAsync(AskAcrossRenewal.LiveAgainWithin);

        (await minting).ShouldBeNull();
    }

    // The microphone is registered with what the server said it is allowed to record, so the
    // browser never carries a cap of its own and changing one needs no client deploy.
    [Fact]
    public async Task TheBrowserIsToldTheCapAndTheFloorTheServerConfigured()
    {
        await using var client = await StartAsync();

        await client.Service<DictationEffect>().RegisterAsync(default, null);

        client.Dictation.Limits.ShouldNotBeNull();
        client.Dictation.Limits!.MaxMs.ShouldBe(120_000);
        client.Dictation.Limits!.MinMs.ShouldBe(400);
    }

    // The limits need a live connection, so they routinely arrive after the first render has
    // already registered the microphone. A cap the browser learned once and never revised is a cap
    // that needs a client deploy to change, which is the thing the limits call exists to avoid.
    [Fact]
    public async Task LimitsThatArriveAfterTheMicrophoneWasRegistered_StillReachTheBrowser()
    {
        await using var client = await StartAsync();
        await client.Service<DictationEffect>().RegisterAsync(default, null);

        client.Dispatcher.Dispatch(new AttachmentLimitsLoaded(
            new AttachmentLimits(1024, 1, [], MaxDictationMs: 4_000, MinDictationMs: 250)));

        await TestChat.Eventually(() => client.Dictation.Limits!.MaxMs == 4_000);
        client.Dictation.Limits!.MinMs.ShouldBe(250);
    }

    private static async Task<ScriptedChatClient> StartAsync()
    {
        var client = new ScriptedChatClient();
        await client.ConnectAsync();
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

    // Voice mode is for talking instead of typing: with something written or attached the row is
    // Send's, and a dictation holds the microphone it would take. Once on, it is the way to end it.
    [Theory]
    [InlineData("", 0, DictationStatus.Idle, false, true)]
    [InlineData("hola", 0, DictationStatus.Idle, false, false)]
    [InlineData("", 1, DictationStatus.Idle, false, false)]
    [InlineData("", 0, DictationStatus.Recording, false, false)]
    [InlineData("", 0, DictationStatus.Latched, false, false)]
    [InlineData("hola", 0, DictationStatus.Idle, true, true)]
    public void TheVoiceButton_IsOfferedOnlyWithNothingToSend_AndAlwaysWhileItIsOn(
        string text, int ready, DictationStatus dictation, bool voiceOn, bool expected) =>
        ComposerSelectors.OffersVoiceMode(text, ready, dictation, voiceOn, speech: true).ShouldBe(expected);

    // Whisper and Kokoro are the household's own voice server's. A household with none connected is
    // offered neither control: the right-hand one is Send, as it is for somebody who never dictates,
    // rather than a microphone that could only say it cannot work.
    [Theory]
    [InlineData("")]
    [InlineData("hola")]
    public void AHouseholdWithoutSpeech_IsOfferedSendAndNoVoiceMode(string text)
    {
        ComposerSelectors.SendControl(text, readyAttachments: 0, DictationStatus.Idle, speech: false)
            .ShouldBe(SendControl.Send);
        ComposerSelectors.OffersVoiceMode(text, 0, DictationStatus.Idle, voiceOn: false, speech: false)
            .ShouldBeFalse();
    }

    // The voice server went away under a conversation: the button stays, since it is how one ends.
    [Fact]
    public void VoiceModeAlreadyOn_KeepsItsButton_WhenSpeechGoesAway() =>
        ComposerSelectors.OffersVoiceMode("", 0, DictationStatus.Idle, voiceOn: true, speech: false).ShouldBeTrue();

    // Until the hub has said otherwise the controls are there: a hub that cannot be asked yet must not
    // cost a household its microphone. Asked as the first load ends, and again whenever the page is
    // live again, so a voice server stopped or started meanwhile is the controls leaving or arriving.
    [Fact]
    public async Task SpeechIsOffered_UntilTheHubSaysTheHouseholdHasNone_AndAskedAgainOnceLiveAgain()
    {
        await using var client = await StartAsync();
        client.Service<DictationEffect>();
        client.Composer.State.Speech.ShouldBeTrue();
        client.Transport.Answer("HasSpeech", false);

        client.Dispatcher.Dispatch(new LoadSpeechAvailability());
        await TestChat.Eventually(() => !client.Composer.State.Speech);

        client.Transport.Answer("HasSpeech", true);
        client.Dispatcher.Dispatch(new ConnectionReconnecting());
        client.Dispatcher.Dispatch(new ConnectionReconnected());
        await TestChat.Eventually(() => client.Composer.State.Speech);
    }

    [Fact]
    public async Task AskedWhileNotLive_TheHouseholdKeepsTheControlsItHad()
    {
        await using var client = await StartAsync();
        client.Service<DictationEffect>();
        client.Transport.Answer("HasSpeech", false);
        client.GoNotLive();

        client.Dispatcher.Dispatch(new LoadSpeechAvailability());

        await global::Tests.Eventually.Settle();
        client.Composer.State.Speech.ShouldBeTrue();
    }
}
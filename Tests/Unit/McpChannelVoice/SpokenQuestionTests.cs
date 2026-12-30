using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// A question put aloud, over the real playback queue, microphone and silence gate: what is faked is the
// speech server on both sides, the speaker verifier, and the frames the satellite sends.
public class SpokenQuestionTests
{
    private const string Download = "¿Apruebas download? Di sí o no.";
    private const string Delete = "¿Apruebas delete? Di sí o no.";
    private static readonly Account _fran = new("home", "fran");
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(30);

    private static SpeakerVerification Recognised(string who) =>
        new(SpeakerDecision.Accepted, 0.8, who, IdentifiedSpeaker: who);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _pump = new();
        private readonly Task _playing;
        private readonly SpokenQuestion _sut;

        public readonly ArmedClock Clock = new();
        public readonly FakeSpeech Speech = new();
        public readonly ScriptedSpeakerVerifier Voices = new();
        public readonly Mock<ITseExtractorClient> Extractor = new();
        public readonly RecordingMetricsPublisher Metrics = new();
        public readonly SilenceGateFactory Gates;
        public readonly SatelliteSession Session;

        // A satellite plays what it was sent in real time; hearsOnTheClock has that wait on the test's clock.
        public Harness(
            int playbackTailMs = 0, double? demoteMarginDb = null, GateSettings? gate = null, bool hearsOnTheClock = false,
            TseMode extraction = TseMode.Off)
        {
            var settings = new VoiceSettings
            {
                FollowUp = new FollowUpSettings { PlaybackTailMs = playbackTailMs, WindowMs = 2000 },
                Tse = new TseSettings { Mode = extraction },
                SpeakerVerification = new SpeakerVerificationSettings { Enabled = true }
            };
            Gates = new SilenceGateFactory(
                settings,
                new WyomingClientSettings
                {
                    SilenceRmsThreshold = 500,
                    TrailingSilenceMs = 200,
                    MaxUtteranceMs = 3000,
                    MinSpeechMs = 100,
                    DemoteMarginDb = demoteMarginDb
                },
                Clock);
            Session = new SatelliteSession(
                "kitchen-01",
                new SatelliteConfig
                {
                    Identity = "household",
                    Room = "Kitchen",
                    Gate = gate,
                    Stt = new SttOverrides { OpenAi = new OpenAiSttOverrides { Language = "es", Prompt = "Mi cocina" } }
                },
                mic: new Microphone("kitchen-01", Gates, Clock));
            // Streaming, as a satellite is from its wake until the hub ends the conversation.
            Send(0, 1);
            _sut = new SpokenQuestion(
                Speech, Speech, Gates, settings, Clock, Metrics, NullLogger<SpokenQuestion>.Instance,
                new CaptureListener(
                    Voices, Extractor.Object, settings,
                    new TseAuditTrail(null, 0, Clock, NullLogger<TseAuditTrail>.Instance), Metrics,
                    NullLogger<CaptureListener>.Instance));
            _playing = Session.Playback.RunAsync(
                (_, _) => Task.CompletedTask, _pump.Token, hearsOnTheClock ? Clock : TimeProvider.System);
        }

        public Task<SpokenAnswer> AskAsync(string question = Download, Account? asker = null, CancellationToken ct = default) =>
            _sut.AskAsync(Session, question, "es", asker, ct);

        public async Task<SpokenAnswer> AskAndHearAsync(Action answer, Account? asker = null)
        {
            var asked = AskAsync(asker: asker);
            await ListeningAsync();
            answer();
            return await asked.WaitAsync(_patience);
        }

        public Task<PlaybackOutcome> Say(IAsyncEnumerable<AudioChunk> audio, PlaybackKind kind) =>
            Session.Playback.Enqueue(new PlaybackJob("opener", kind, AnnouncePriority.Normal, audio)).Completed;

        public Task ListeningAsync() => Eventually.Until(() => Session.Mic.IsOpen, "the microphone to open for the answer");

        // Constant-amplitude S16LE, for which the RMS is the amplitude itself; 100 ms a chunk.
        public void Send(short level, int chunks)
        {
            foreach (var _ in Enumerable.Range(0, chunks))
            {
                Session.Mic.Feed(Level(level));
            }
        }

        // The pause first, because the gate measures the room from the capture's first frames.
        public void SaySomething()
        {
            Send(0, 1);
            Send(8000, 3);
            Send(0, 5);
        }

        // An answer in an audible room: the capture opens on the room itself, and the person speaks over it.
        public void SaySomethingOverTheRoom()
        {
            Send(4000, 5);
            Send(12_000, 2);
            Send(0, 2);
        }

        public UtteranceCapture OpenForATurn() => Session.Mic.Open(Gates.Create(Session.SatelliteId, Session.Config));

        // What the satellite's next capture takes the room to be, on one loud frame: far below it where the
        // room-noise memory caps it, the frame's own level where nothing was remembered.
        public double FloorOfTheNextCapture()
        {
            var next = Gates.Create(Session.SatelliteId, Session.Config);
            var loud = Level(4000);
            next.Process(
                loud.Data.Span, loud.Format.SampleRateHz, loud.Format.SampleWidthBytes, loud.Format.Channels);
            return next.FloorRms;
        }

        // What the drain does to the queue of a satellite that went away.
        public async Task GoAwayAsync()
        {
            await _pump.StopAsync(_playing);
            Session.Playback.DiscardUnplayed();
        }

        public async ValueTask DisposeAsync()
        {
            await _pump.StopAsync(_playing);
            _pump.Dispose();
        }

        private static AudioChunk Level(short level)
        {
            var pcm = new byte[3200];
            for (var i = 0; i < pcm.Length; i += 2)
            {
                pcm[i] = (byte)(level & 0xFF);
                pcm[i + 1] = (byte)(level >> 8);
            }

            return new AudioChunk { Data = pcm, Format = AudioFormat.WyomingStandard };
        }
    }

    [Fact]
    public async Task AnAnswer_IsHandedBackAsItWasWrittenDown()
    {
        await using var h = new Harness();
        h.Speech.Transcript = "sí, claro";

        (await h.AskAndHearAsync(h.SaySomething)).ShouldBe(new SpokenAnswer.Heard("sí, claro"));

        h.Speech.Said.ShouldHaveSingleItem().ShouldBe((Download, "es"));
        h.Session.Mic.IsOpen.ShouldBeFalse();
    }

    // As anything said to this satellite is: in its language and with its own prompt.
    [Fact]
    public async Task AnAnswer_IsWrittenDownUnderTheSatellitesOwnSettings()
    {
        await using var h = new Harness();
        h.Voices.Answer = Recognised("fran");

        await h.AskAndHearAsync(h.SaySomething, asker: _fran);

        var options = h.Speech.Transcribed.ShouldHaveSingleItem();
        options.Language.ShouldBe("es");
        options.PromptTemplate.ShouldBe("Mi cocina");
        options.Room.ShouldBe("Kitchen");
    }

    [Fact]
    public async Task AnAnswerInALoudRoom_IsTheVoiceTakenOutOfIt()
    {
        await using var h = new Harness(extraction: TseMode.Always);
        h.Voices.Answer = Recognised("fran");
        h.Extractor
            .Setup(e => e.ExtractAsync(It.IsAny<byte[]>(), "kitchen-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TseExtractReply(
                [new ExtractedVoice("fran", new AudioChunk { Data = new byte[6400], Format = AudioFormat.WyomingStandard }, -3)]));

        (await h.AskAndHearAsync(h.SaySomething, asker: _fran)).ShouldBe(new SpokenAnswer.Heard("sí"));

        h.Metrics.Published.OfType<VoiceEvent>().ShouldContain(e => e.Metric == VoiceMetric.TseInvoked && e.Speaker == "fran");
    }

    // Another enrolled person's voice, or one nobody enrolled. What they said is not even written down.
    [Theory]
    [InlineData(SpeakerDecision.Accepted, "laura")]
    [InlineData(SpeakerDecision.Rejected, null)]
    public async Task AVoiceThatIsNotTheAskers_IsAnotherVoice(SpeakerDecision decision, string? who)
    {
        await using var h = new Harness();
        h.Voices.Answer = new SpeakerVerification(decision, 0.8, who, IdentifiedSpeaker: who);

        (await h.AskAndHearAsync(h.SaySomething, asker: _fran)).ShouldBe(new SpokenAnswer.AnotherVoice());

        h.Speech.Transcribed.ShouldBeEmpty();
    }

    // A word as short as "sí" is too little to tell a voice by, and a doubtful match names nobody: both are
    // the asker's, who was recognised at that satellite a moment ago.
    [Theory]
    [InlineData(SpeakerDecision.Skipped)]
    [InlineData(SpeakerDecision.Unavailable)]
    [InlineData(SpeakerDecision.Accepted)]
    public async Task AVoiceNobodyCanTell_IsTheAskers(SpeakerDecision decision)
    {
        await using var h = new Harness();
        h.Voices.Answer = new SpeakerVerification(decision);

        (await h.AskAndHearAsync(h.SaySomething, asker: _fran)).ShouldBe(new SpokenAnswer.Heard("sí"));
    }

    // The voice guest is nobody, so whoever answers aloud answers.
    [Fact]
    public async Task AQuestionOfNobodys_IsAnsweredByWhoeverAnswersAloud()
    {
        await using var h = new Harness();
        h.Voices.Answer = new SpeakerVerification(SpeakerDecision.Rejected, 0.1);

        (await h.AskAndHearAsync(h.SaySomething)).ShouldBe(new SpokenAnswer.Heard("sí"));
    }

    // The two halves of what listening for an answer is. Closing the microphone pays what it measured into
    // the room-noise memory, so a satellite used mostly for confirmations still learns its room. And it is
    // no turn: a turn start or a speech end marked here would be reported against the turn in flight, so
    // what is said next must still find both anchors unset.
    [Fact]
    public async Task NobodySayingAnything_IsSilence_WhichTeachesTheRoomAndAnchorsNoTurn()
    {
        await using var h = new Harness();

        (await h.AskAndHearAsync(() => h.Send(90, 25))).ShouldBe(new SpokenAnswer.Silence());

        h.Speech.Transcribed.ShouldBeEmpty();
        h.FloorOfTheNextCapture().ShouldBe(90, tolerance: 5);
        FirstAudioTiming? timing = null;
        await h.Session.Playback.Enqueue(PlaybackFakes.Job("after", PlaybackKind.Announce) with
        {
            OnFirstAudio = t =>
            {
                timing = t;
                return Task.CompletedTask;
            }
        }).Completed.WaitAsync(_patience);
        timing.ShouldNotBeNull();
        timing.SinceTurnStart.ShouldBeNull();
        timing.SinceSpeechEnd.ShouldBeNull();
    }

    // The microphone measures the room from its own first frames, which are the room the person is already
    // talking over: with nothing remembered of it the floor freezes 10 dB under their voice, and a "sí" the
    // satellite plainly heard is discarded. What the wake turn learned a moment ago is what keeps it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAnswerInAnAudibleRoom_IsHeardOnlyByWhatIsRememberedOfTheRoom(bool remembered)
    {
        await using var h = new Harness(demoteMarginDb: 20);
        if (remembered)
        {
            h.Gates.RecordRoomLevel("kitchen-01", 200);
        }

        (await h.AskAndHearAsync(h.SaySomethingOverTheRoom))
            .ShouldBe(remembered ? new SpokenAnswer.Heard("sí") : new SpokenAnswer.Silence());
    }

    // The gate is the satellite's own, as its wake turns' is: this one's bar stands above the answer.
    [Fact]
    public async Task AnAnswerUnderTheSatellitesOwnBar_IsSilence()
    {
        await using var h = new Harness(gate: new GateSettings { SilenceRmsThreshold = 50_000 });

        (await h.AskAndHearAsync(() =>
        {
            h.SaySomething();
            h.Send(0, 20);
        })).ShouldBe(new SpokenAnswer.Silence());
    }

    [Fact]
    public async Task TheEchoGuard_IsWaitedOutOnTheInjectedClock()
    {
        await using var h = new Harness(playbackTailMs: 400);

        var asked = h.AskAsync();
        await h.Clock.WaitForLiveAsync(TimeSpan.FromMilliseconds(400));
        h.Session.Mic.IsOpen.ShouldBeFalse();
        h.Clock.Advance(TimeSpan.FromMilliseconds(400));
        await h.ListeningAsync();
        h.SaySomething();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Heard("sí"));
    }

    // Answered on Telegram while the satellite still listens.
    [Fact]
    public async Task CalledOffWhileListening_StopsAndClosesTheMicrophone()
    {
        await using var h = new Harness();
        using var calledOff = new CancellationTokenSource();

        var asked = h.AskAsync(ct: calledOff.Token);
        await h.ListeningAsync();
        await calledOff.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(asked);
        h.Session.Mic.IsOpen.ShouldBeFalse();
    }

    // Answered on Telegram while the satellite was still asking: it went on asking a question nobody waited on,
    // and what was said next waited behind it.
    [Fact]
    public async Task CalledOffWhileItIsBeingSaid_IsSaidNoFurther()
    {
        await using var h = new Harness();
        using var calledOff = new CancellationTokenSource();
        var said = h.Speech.SaysUntilLetGo();

        var asked = h.AskAsync(ct: calledOff.Token);
        await said.Started.WaitAsync(_patience);
        await calledOff.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(asked);
        (await h.Say(PlaybackFakes.Audio(), PlaybackKind.Reply).WaitAsync(_patience)).Kind.ShouldBe(PlaybackOutcomeKind.Drained);
    }

    // The calls of one message are asked about at once, and a question cuts in on whatever is being said: the
    // second cut the first short, or took its microphone.
    [Fact]
    public async Task TwoAskedAtOnce_AreSaidAndAnsweredOneAfterTheOther()
    {
        await using var h = new Harness();
        var said = h.Speech.SaysUntilLetGo();

        var first = h.AskAsync();
        await said.Started.WaitAsync(_patience);
        var second = h.AskAsync(Delete);
        said.Finish();
        await h.ListeningAsync();
        h.SaySomething();

        (await first.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Heard("sí"));
        await Eventually.Until(() => h.Speech.Said.Count == 2, "the second to be said");
        await h.ListeningAsync();
        h.Speech.Transcript = "no";
        h.SaySomething();
        (await second.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Heard("no"));
        h.Speech.Said.Select(s => s.Text).ShouldBe([Download, Delete]);
    }

    // The conversation is over for the satellite: it was told to listen for its wake word again, so it would
    // say the question and send back no answer to it.
    [Fact]
    public async Task ASatelliteThatIsNotStreaming_IsNotAskedAloud()
    {
        await using var h = new Harness();
        h.Session.Mic.ForceEnd();

        (await h.AskAsync().WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());

        h.Speech.Said.ShouldBeEmpty();
    }

    // The question of a turn the person has moved on from. Taking the microphone from their new one would lose
    // what they are saying, and leave the satellite streaming with nobody to end it.
    [Fact]
    public async Task APersonAlreadySpeakingToTheSatellite_IsNotAskedOverTheirOwnWords()
    {
        await using var h = new Harness();
        var theirs = h.OpenForATurn();

        (await h.AskAsync().WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());

        h.Speech.Said.ShouldBeEmpty();
        theirs.Completed.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task ATurnOpenedWhileTheQuestionIsSaid_KeepsTheMicrophone()
    {
        await using var h = new Harness();
        var said = h.Speech.SaysUntilLetGo();

        var asked = h.AskAsync();
        await said.Started.WaitAsync(_patience);
        var theirs = h.OpenForATurn();
        said.Finish();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
        theirs.Completed.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task AWakeWhileItListens_TakesTheMicrophone()
    {
        await using var h = new Harness();
        var asked = h.AskAsync();
        await h.ListeningAsync();

        var theirs = h.OpenForATurn();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
        h.Session.Mic.IsOpen.ShouldBeTrue();
        theirs.Completed.IsCompleted.ShouldBeFalse();
    }

    // A listening microphone like any wake turn's: the arbiter can ask it what it heard during another
    // satellite's wake word, and take it. It has re-armed the satellite by then, so what was heard is no
    // answer, and it never established what silence sounds like here.
    [Fact]
    public async Task TheArbiterTakingTheAnswerAway_IsUnheard_AndTeachesNothingOfTheRoom()
    {
        await using var h = new Harness();
        var asked = h.AskAsync();
        await h.ListeningAsync();
        h.Send(90, 1);

        h.Session.Mic.Activity.ShouldNotBeNull();
        h.Session.Mic.TryAbort().ShouldBeTrue();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
        h.Speech.Transcribed.ShouldBeEmpty();
        h.FloorOfTheNextCapture().ShouldBeGreaterThan(1000);
    }

    // Its link dropped, or its frames stopped on a link that is up.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASatelliteLostWhileItListens_IsUnheard(bool linkDropped)
    {
        await using var h = new Harness();
        var asked = h.AskAsync();
        await h.ListeningAsync();

        if (linkDropped)
        {
            h.Session.Mic.Disconnect();
        }
        else
        {
            await h.Clock.AdvancePastAsync(Microphone.FrameGap);
        }

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
    }

    // The turn's own time ran out as it listened, and the satellite was told the conversation is over: the
    // person had not their time to answer, so that is no silence of theirs, and there are no words in it.
    [Fact]
    public async Task ASatelliteThatStopsStreamingBeforeAnybodySpoke_IsUnheard()
    {
        await using var h = new Harness();

        (await h.AskAndHearAsync(() =>
        {
            h.Send(0, 3);
            h.Session.Mic.ForceEnd();
        })).ShouldBe(new SpokenAnswer.Unheard());

        h.Speech.Transcribed.ShouldBeEmpty();
    }

    // The words are lost, not refused: somebody may have said yes.
    [Fact]
    public async Task AnAnswerThatCouldNotBeWrittenDown_IsUnheard()
    {
        await using var h = new Harness();
        h.Speech.TranscriptionFailure = new HttpRequestException("the speech server is down");

        (await h.AskAndHearAsync(h.SaySomething)).ShouldBe(new SpokenAnswer.Unheard());

        var error = h.Metrics.Published.OfType<VoiceEvent>().ShouldHaveSingleItem();
        error.Metric.ShouldBe(VoiceMetric.SttError);
        error.SatelliteId.ShouldBe("kitchen-01");
    }

    // Nobody heard a question that was not said to the end, so nobody is listened for: a silence after it
    // would be taken for the person's.
    [Fact]
    public async Task AQuestionThatCouldNotBeSynthesised_IsUnheard_AndNobodyIsListenedFor()
    {
        await using var h = new Harness();
        h.Speech.Audio = _ => PlaybackFakes.ThrowingAudio();

        (await h.AskAsync().WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());

        h.Session.Mic.IsOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task AQuestionWithNoSoundInIt_IsUnheard()
    {
        await using var h = new Harness();
        h.Speech.Audio = _ => PlaybackFakes.Audio(count: 0);

        (await h.AskAsync().WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
    }

    // A speech server that takes the text and never answers held the question, and the turn, for good.
    [Fact]
    public async Task ASpeechServerThatNeverAnswers_IsUnheard()
    {
        await using var h = new Harness();
        var said = h.Speech.SaysUntilLetGo();

        var asked = h.AskAsync();
        await said.Started.WaitAsync(_patience);
        await h.Clock.AdvancePastAsync(SpokenQuestion.SayWithin);

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
    }

    // An alarm cuts whatever is being said. What was cut is not said again: it would cut the alarm's next ring
    // in turn.
    [Fact]
    public async Task AQuestionCutShort_IsUnheard()
    {
        await using var h = new Harness();
        var said = h.Speech.SaysUntilLetGo();

        var asked = h.AskAsync();
        await said.Started.WaitAsync(_patience);
        h.Session.Playback.Enqueue(PlaybackFakes.Job("alarm", PlaybackKind.Alarm) with { Priority = AnnouncePriority.High });

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
    }

    [Fact]
    public async Task ASatelliteGoneWhileItIsAsked_IsUnheard()
    {
        await using var h = new Harness();
        var said = h.Speech.SaysUntilLetGo();

        var asked = h.AskAsync();
        await said.Started.WaitAsync(_patience);
        await h.GoAwayAsync();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
    }

    // "Voy a abrir la puerta. ¿Apruebas unlock?": what the turn said before its question is its own, and a
    // question cuts in on whatever is being said.
    [Theory]
    [InlineData(PlaybackKind.Preamble)]
    [InlineData(PlaybackKind.Reply)]
    public async Task WhatItsTurnSaidBeforeIt_IsHeardOut_AndTheQuestionFollows(PlaybackKind kind)
    {
        await using var h = new Harness();
        var opener = new GatedAudio();
        var said = h.Say(opener.Play(default), kind);
        var rest = h.Say(PlaybackFakes.Audio(), kind);
        await opener.Started.WaitAsync(_patience);

        var asked = h.AskAsync();
        await Eventually.Settle();
        h.Speech.Said.ShouldBeEmpty();
        opener.Finish();
        await h.ListeningAsync();
        h.SaySomething();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Heard("sí"));
        (await said).Kind.ShouldBe(PlaybackOutcomeKind.Drained);
        (await rest).Kind.ShouldBe(PlaybackOutcomeKind.Drained);
    }

    // The question goes with the words an alarm cut: asked then, it would cut the alarm's ring in turn.
    [Fact]
    public async Task AnAlarmOverWhatItsTurnSaidBeforeIt_CutsTheQuestionToo()
    {
        await using var h = new Harness();
        var opener = new GatedAudio();
        var said = h.Say(opener.Play(default), PlaybackKind.Preamble);
        await opener.Started.WaitAsync(_patience);

        // Ringing until the question has gone: one over before the question looks is no alarm in its way.
        var ringing = new GatedAudio();
        var asked = h.AskAsync();
        var ring = h.Session.Playback.Enqueue(new PlaybackJob(
            "ring", PlaybackKind.Alarm, AnnouncePriority.High, ringing.Play(default))).Completed;

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
        (await said).Kind.ShouldBe(PlaybackOutcomeKind.Preempted);
        ringing.Finish();
        (await ring.WaitAsync(_patience)).Kind.ShouldBe(PlaybackOutcomeKind.Drained);
        h.Speech.Said.ShouldBeEmpty();
    }

    // Speech is written faster than it plays, so an alarm mostly comes once the opener is all sent and is
    // still being heard: it then ends heard out, and the question after it cut the ring that waited for it.
    [Fact]
    public async Task AnAlarmWhileTheLastOfWhatItsTurnSaidIsHeard_IsNotCutByTheQuestion()
    {
        var second = TimeSpan.FromSeconds(1);
        await using var h = new Harness(hearsOnTheClock: true);
        var ringing = new GatedAudio();
        var said = h.Say(written(new AudioChunk { Data = new byte[32_000], Format = AudioFormat.WyomingStandard }), PlaybackKind.Preamble);
        await h.Clock.WaitForLiveAsync(second);

        var asked = h.AskAsync();
        _ = h.Session.Playback.Enqueue(new PlaybackJob(
            "ring", PlaybackKind.Alarm, AnnouncePriority.High, ringing.Play(default)));
        h.Clock.Advance(second);

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
        (await said).Kind.ShouldBe(PlaybackOutcomeKind.Drained);
        h.Speech.Said.ShouldBeEmpty();

        static async IAsyncEnumerable<AudioChunk> written(AudioChunk chunk)
        {
            yield return chunk;
            await Task.Yield();
        }
    }

    // The second call of a message, asked once the first question went with the alarm, and a turn that said nothing
    // before its call: neither has words left to wait for, and the ring is no less an alarm's.
    [Fact]
    public async Task AnAlarmRinging_IsNotCutByAQuestionWithNothingSaidBeforeIt()
    {
        await using var h = new Harness();
        var ringing = new GatedAudio();
        var ring = h.Session.Playback.Enqueue(new PlaybackJob(
            "ring", PlaybackKind.Alarm, AnnouncePriority.High, ringing.Play(default))).Completed;
        await ringing.Started.WaitAsync(_patience);

        (await h.AskAsync().WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());

        ringing.Finish();
        (await ring.WaitAsync(_patience)).Kind.ShouldBe(PlaybackOutcomeKind.Drained);
        h.Speech.Said.ShouldBeEmpty();
    }

    // Cut by something said that was no alarm: the person is there to be asked, and the question went unasked with
    // nobody told.
    [Fact]
    public async Task WhatItsTurnSaidBeforeIt_CutByNoAlarm_HoldsUpNoQuestion()
    {
        await using var h = new Harness();
        var opener = new GatedAudio();
        var said = h.Say(opener.Play(default), PlaybackKind.Preamble);
        await opener.Started.WaitAsync(_patience);

        var asked = h.AskAsync();
        h.Session.Playback.Enqueue(PlaybackFakes.Job("dinner", PlaybackKind.Announce) with { Priority = AnnouncePriority.High });

        await h.ListeningAsync();
        h.SaySomething();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Heard("sí"));
        (await said).Kind.ShouldBe(PlaybackOutcomeKind.Preempted);
    }

    [Fact]
    public async Task AnotherChannelAnsweringWhileItWaitsForWhatItsTurnSaid_LeavesItUnsaid()
    {
        await using var h = new Harness();
        using var calledOff = new CancellationTokenSource();
        var opener = new GatedAudio();
        var said = h.Say(opener.Play(default), PlaybackKind.Preamble);
        await opener.Started.WaitAsync(_patience);

        var asked = h.AskAsync(ct: calledOff.Token);
        await calledOff.CancelAsync();
        opener.Finish();

        await Should.ThrowAsync<OperationCanceledException>(asked);
        (await said.WaitAsync(_patience)).Kind.ShouldBe(PlaybackOutcomeKind.Drained);
        h.Speech.Said.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASatelliteGoneOverWhatItsTurnSaidBeforeIt_IsUnheard()
    {
        await using var h = new Harness();
        var opener = new GatedAudio();
        _ = h.Say(opener.Play(default), PlaybackKind.Preamble);
        await opener.Started.WaitAsync(_patience);

        var asked = h.AskAsync();
        await h.GoAwayAsync();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
        h.Speech.Said.ShouldBeEmpty();
    }

    // Somebody woke the satellite over the opener: they are on a later turn than the question's.
    [Fact]
    public async Task ATurnOpenedOverWhatItsTurnSaidBeforeIt_IsNotTalkedOver()
    {
        await using var h = new Harness();
        var opener = new GatedAudio();
        _ = h.Say(opener.Play(default), PlaybackKind.Preamble);
        await opener.Started.WaitAsync(_patience);

        var asked = h.AskAsync();
        var theirs = h.OpenForATurn();
        opener.Finish();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
        h.Speech.Said.ShouldBeEmpty();
        theirs.Completed.IsCompleted.ShouldBeFalse();
    }

    // The opener could not be said. The question still can.
    [Fact]
    public async Task WhatItsTurnSaidBeforeIt_ThatFailed_HoldsUpNoQuestion()
    {
        await using var h = new Harness();
        var failed = h.Say(PlaybackFakes.ThrowingAudio(), PlaybackKind.Preamble);

        (await h.AskAndHearAsync(h.SaySomething)).ShouldBe(new SpokenAnswer.Heard("sí"));

        (await failed).Kind.ShouldBe(PlaybackOutcomeKind.Failed);
    }

    // A speech server that takes the opener and never answers held the question, and the turn, for good.
    [Fact]
    public async Task WhatItsTurnSaidBeforeIt_ThatNeverComes_IsCutInOn()
    {
        await using var h = new Harness();
        var opener = new GatedAudio();
        var said = h.Say(opener.Play(default), PlaybackKind.Preamble);
        await opener.Started.WaitAsync(_patience);

        var asked = h.AskAsync();
        await h.Clock.WaitForLiveAsync(SpokenQuestion.SayWithin);
        h.Clock.Advance(SpokenQuestion.SayWithin - TimeSpan.FromSeconds(1));
        h.Speech.Said.ShouldBeEmpty();
        h.Send(0, 1);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await h.ListeningAsync();
        h.SaySomething();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Heard("sí"));
        (await said).Kind.ShouldBe(PlaybackOutcomeKind.Preempted);
    }

    // The household's speech server, both ways: what it was asked to say, and what it writes down.
    private sealed class FakeSpeech : ITextToSpeech, ISpeechToText
    {
        public List<(string Text, string? Language)> Said { get; } = [];
        public List<TranscriptionOptions> Transcribed { get; } = [];
        public Func<CancellationToken, IAsyncEnumerable<AudioChunk>> Audio { get; set; } = _ => PlaybackFakes.Audio();
        public string Transcript { get; set; } = "sí";
        public Exception? TranscriptionFailure { get; set; }

        public GatedAudio SaysUntilLetGo()
        {
            var gated = new GatedAudio();
            Audio = gated.Play;
            return gated;
        }

        public IAsyncEnumerable<AudioChunk> SynthesizeAsync(string text, SynthesisOptions options, CancellationToken ct)
        {
            Said.Add((text, options.Language));
            return Audio(ct);
        }

        public Task<TranscriptionResult> TranscribeAsync(
            IAsyncEnumerable<AudioChunk> audio, TranscriptionOptions options, CancellationToken ct)
        {
            Transcribed.Add(options);
            return TranscriptionFailure is { } failure
                ? Task.FromException<TranscriptionResult>(failure)
                : Task.FromResult(new TranscriptionResult { Text = Transcript, Confidence = 0.9 });
        }
    }
}
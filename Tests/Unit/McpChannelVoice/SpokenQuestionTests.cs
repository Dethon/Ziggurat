using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// A question put aloud, over the real playback queue and microphone: what is faked is the speech
// server on both sides, the speaker verifier and the satellite's frames.
public sealed class SpokenQuestionTests : IAsyncDisposable
{
    private const string Question = "¿Apruebas download? Di sí o no.";
    private static readonly Account _fran = new("home", "fran");
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(30);

    private readonly ArmedClock _clock = new();
    private readonly FakeSpeech _speech = new();
    private readonly ScriptedSpeakerVerifier _voices = new();
    private readonly CancellationTokenSource _pump = new();
    private readonly SatelliteSession _session;
    private readonly SilenceGateFactory _gates;
    private readonly Task _playing;
    private VoiceSettings _settings = new() { FollowUp = new FollowUpSettings { PlaybackTailMs = 0, WindowMs = 2000 } };

    public SpokenQuestionTests()
    {
        _gates = new SilenceGateFactory(
            _settings,
            new WyomingClientSettings
            {
                SilenceRmsThreshold = 500,
                TrailingSilenceMs = 200,
                MaxUtteranceMs = 3000,
                MinSpeechMs = 100
            },
            _clock);
        _session = new SatelliteSession(
            "kitchen-01",
            new SatelliteConfig
            {
                Identity = "household",
                Room = "Kitchen",
                Stt = new SttOverrides { OpenAi = new OpenAiSttOverrides { Language = "es", Prompt = "Mi cocina" } }
            },
            mic: new Microphone("kitchen-01", _gates, _clock));
        // Streaming, as a satellite is from its wake until the hub ends the conversation.
        Send(0, 1);
        _playing = _session.Playback.RunAsync((_, _) => Task.CompletedTask, _pump.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await _pump.StopAsync(_playing);
        _pump.Dispose();
    }

    private Task<SpokenAnswer> AskAsync(string question = Question, Account? asker = null, CancellationToken ct = default) =>
        new SpokenQuestion(_speech, _speech, _gates, _settings, _clock, NullLogger<SpokenQuestion>.Instance, _voices)
            .AskAsync(_session, question, "es", asker, ct);

    private Task ListeningAsync() => Eventually.Until(() => _session.Mic.IsOpen, "the microphone to open for the answer");

    // Constant-amplitude S16LE, 100 ms a chunk at 16 kHz mono.
    private void Send(short level, int chunks)
    {
        var pcm = new byte[3200];
        for (var i = 0; i < pcm.Length; i += 2)
        {
            pcm[i] = (byte)(level & 0xFF);
            pcm[i + 1] = (byte)(level >> 8);
        }

        foreach (var _ in Enumerable.Range(0, chunks))
        {
            _session.Mic.Feed(new AudioChunk { Data = pcm, Format = AudioFormat.WyomingStandard });
        }
    }

    // A breath, a word and the silence after it: the pause first, because the gate measures the room from
    // the capture's first frames.
    private void SaySomething()
    {
        Send(0, 1);
        Send(8000, 3);
        Send(0, 5);
    }

    [Fact]
    public async Task AnAnswer_IsHandedBackAsItWasWrittenDown()
    {
        _speech.Transcript = "sí, claro";

        var asked = AskAsync();
        await ListeningAsync();
        SaySomething();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Heard("sí, claro"));
        _speech.Said.ShouldHaveSingleItem().ShouldBe((Question, "es"));
        _session.Mic.IsOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task NobodySayingAnything_IsSilence()
    {
        var asked = AskAsync();
        await ListeningAsync();
        Send(0, 25);

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Silence());
        _speech.Transcribed.ShouldBeEmpty();
    }

    // As anything said to this satellite is: in its language, with its own prompt, and drawn out of the
    // noise by the voice that was recognised.
    [Fact]
    public async Task AnAnswer_IsWrittenDownUnderTheSatellitesOwnSettings()
    {
        _voices.Answer = new SpeakerVerification(SpeakerDecision.Accepted, 0.8, "fran", IdentifiedSpeaker: "fran");

        var asked = AskAsync(asker: _fran);
        await ListeningAsync();
        SaySomething();
        await asked.WaitAsync(_patience);

        var options = _speech.Transcribed.ShouldHaveSingleItem();
        options.Language.ShouldBe("es");
        options.PromptTemplate.ShouldBe("Mi cocina");
        options.SatelliteId.ShouldBe("kitchen-01");
        options.Room.ShouldBe("Kitchen");
        options.TargetSpeaker.ShouldBe("fran");
        options.NoiseFloorRms.ShouldNotBeNull();
    }

    // The conversation is over for the satellite: it was told to listen for its wake word again, so it would
    // say the question and send back no answer to it.
    [Fact]
    public async Task ASatelliteThatIsNotStreaming_IsNotAskedAloud()
    {
        _session.Mic.ForceEnd();

        (await AskAsync().WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());

        _speech.Said.ShouldBeEmpty();
    }

    // Nobody heard a question that was not said to the end, so nobody is listened for: a silence after it
    // would be taken for the person's.
    [Fact]
    public async Task AQuestionThatCouldNotBeSynthesised_IsUnheard_AndNobodyIsListenedFor()
    {
        _speech.Audio = _ => PlaybackFakes.ThrowingAudio();

        (await AskAsync().WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());

        _session.Mic.IsOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task AQuestionWithNoSoundInIt_IsUnheard()
    {
        _speech.Audio = _ => PlaybackFakes.Audio(count: 0);

        (await AskAsync().WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
    }

    // An alarm, or an alert being dismissed, cuts whatever is being said. What was cut is not said again:
    // it would cut the alarm's next ring in turn.
    [Fact]
    public async Task AQuestionCutShort_IsUnheard()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _speech.Audio = ct => EndlessAudio(started, ct);

        var asked = AskAsync();
        await started.Task.WaitAsync(_patience);
        _session.Playback.PreemptCurrent();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
    }

    [Fact]
    public async Task ASatelliteGoneWhileItIsAsked_IsUnheard()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _speech.Audio = ct => EndlessAudio(started, ct);

        var asked = AskAsync();
        await started.Task.WaitAsync(_patience);
        await _pump.StopAsync(_playing);
        _session.Playback.DiscardUnplayed();

        (await asked.WaitAsync(_patience)).ShouldBe(new SpokenAnswer.Unheard());
    }

    private static async IAsyncEnumerable<AudioChunk> EndlessAudio(
        TaskCompletionSource started, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        yield return PlaybackFakes.Chunk();
        started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    // The household's speech server, both ways: what it was asked to say, and what it writes down.
    private sealed class FakeSpeech : ITextToSpeech, ISpeechToText
    {
        public List<(string Text, string? Language)> Said { get; } = [];
        public List<TranscriptionOptions> Transcribed { get; } = [];
        public Func<CancellationToken, IAsyncEnumerable<AudioChunk>> Audio { get; set; } = _ => PlaybackFakes.Audio();
        public string Transcript { get; set; } = "sí";

        public IAsyncEnumerable<AudioChunk> SynthesizeAsync(string text, SynthesisOptions options, CancellationToken ct)
        {
            Said.Add((text, options.Language));
            return Audio(ct);
        }

        public Task<TranscriptionResult> TranscribeAsync(
            IAsyncEnumerable<AudioChunk> audio, TranscriptionOptions options, CancellationToken ct)
        {
            Transcribed.Add(options);
            return Task.FromResult(new TranscriptionResult { Text = Transcript, Confidence = 0.9 });
        }
    }
}
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Voice;
using Domain.Monitor;
using McpChannelVoice.Services;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// How the voice hub speaks an agent's streamed reply, split by concern:
//   ReplySpeakerTests.cs                what a reply chunk turns into, and settling the turn on it
//   ReplySpeakerTests.Preamble.cs       the first tool call's acknowledgement
//   ReplySpeakerTests.Metrics.cs        latency spans and the dispatch stamp
//   ReplySpeakerTests.Streaming.cs      speaking sentence runs before the answer ends
//   ReplySpeakerTests.PlaybackQueue.cs  prefetch, preemption and a queue that refuses
//   ReplySpeakerTests.TurnKey.cs        which turn a reply answers
public partial class ReplySpeakerTests
{
    private readonly SatelliteSession _session;

    // Standing in for CaptureSession: the turn anchors belong to ITurnAnchor, not to the
    // playback queue every producer holds.
    private ITurnAnchor Anchors => _session.Playback;
    private readonly SatelliteSessionRegistry _sessions = new();
    private readonly ReplyTextAccumulator _accumulator = new();
    private readonly Mock<ITextToSpeech> _tts = new();
    private readonly IMetricsPublisher _metrics;
    private readonly string _conversationId;
    private readonly ReplySpeaker _speaker;
    private readonly List<VoiceEvent> _published = [];
    private readonly ArmedClock _clock = new(DateTimeOffset.UtcNow);

    // The conversation mapping's own clock: its idle timer is what tears a voice conversation down,
    // and one test advances it to reach that teardown.
    private readonly FakeTimeProvider _conversationClock = new(DateTimeOffset.UtcNow);
    private static readonly TimeSpan _conversationLifetime = TimeSpan.FromMinutes(5);

    public ReplySpeakerTests()
    {
        _session = new SatelliteSession("kitchen-01",
            new SatelliteConfig { Identity = "household", Room = "Kitchen" });
        _sessions.Register(_session);

        var factory = new FakeTopicMinter();

        var manager = new VoiceConversationManager(
            factory, _accumulator, _conversationClock,
            _conversationLifetime, NullLogger<VoiceConversationManager>.Instance);

        _conversationId = manager.GetOrCreateAsync(_session, "agent-1", default).GetAwaiter().GetResult();

        _tts.Setup(t => t.SynthesizeAsync(
                It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns<string, SynthesisOptions, CancellationToken>((text, _, _) => EmptyAudio(text));

        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e =>
            {
                if (e is VoiceEvent v)
                {
                    lock (_published)
                    { _published.Add(v); }
                }
            });
        _metrics = metrics.Object;

        _speaker = Speaker(new VoiceSettings());
    }

    private ReplySpeaker Speaker(VoiceSettings settings) => Speaker(settings, _metrics);

    private ReplySpeaker Speaker(VoiceSettings settings, IMetricsPublisher metrics) => new(
        _accumulator, _tts.Object, settings, metrics, _clock, NullLogger<ReplySpeaker>.Instance);

    // The session is looked up per call rather than captured, because two tests swap in a session
    // built with a different playback queue.
    private void Say(ReplySpeaker speaker, string content, ReplyContentType contentType, bool isComplete)
    {
        var session = _sessions.Get("kitchen-01")!;
        speaker.SpeakUtteranceReply(session, new SendReplyParams
        {
            ConversationId = _conversationId,
            Content = content,
            ContentType = contentType,
            IsComplete = isComplete,
            // A test that stamps no key gets the missing-key fallback.
            TurnKey = session.Turn.TurnKey,
            AgentInitiated = false
        });
    }

    private void SayFor(string? turnKey, string content, ReplyContentType contentType,
        bool isComplete, bool? agentInitiated = false) =>
        _speaker.SpeakUtteranceReply(_sessions.Get("kitchen-01")!, new SendReplyParams
        {
            ConversationId = _conversationId,
            Content = content,
            ContentType = contentType,
            IsComplete = isComplete,
            TurnKey = turnKey,
            AgentInitiated = agentInitiated
        });

    // The public preamble entry: what the voice approval tool's notify branch calls on the
    // first tool call of a turn.
    private void Preamble(ReplySpeaker speaker) =>
        speaker.SpeakPreamble(_sessions.Get("kitchen-01")!, _conversationId);

    private static async IAsyncEnumerable<AudioChunk> EmptyAudio(string label)
    {
        yield return new AudioChunk
        {
            Data = System.Text.Encoding.UTF8.GetBytes(label),
            Format = AudioFormat.WyomingStandard
        };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<AudioChunk> ThrowingAudio()
    {
        await Task.Yield();
        throw new InvalidOperationException("Wyoming TTS error: piper crashed");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public async Task SpeakUtteranceReply_ReplySynthesisThrows_ResolvesTurnSilentInsteadOfWedgingTheMic()
    {
        // A Wyoming TTS `error` event throws; the job's failed outcome must settle the turn silent, or
        // the mic stays wedged until the ~120 s ReplyTimeoutMs.
        _tts.Setup(t => t.SynthesizeAsync(
                It.IsAny<string>(), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns<string, SynthesisOptions, CancellationToken>((_, _, _) => ThrowingAudio());

        _session.Turn.Reset();
        var turn = _session.Turn.AwaitSpoken();

        Say(_speaker, "hola", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);

        var spoke = await turn.WaitAsync(TimeSpan.FromSeconds(2)); // resolves promptly, not after a timeout
        await run.StopAsync(pump);

        spoke.ShouldBeFalse(); // no audio actually played -> end conversation + re-arm, not "spoken"
    }

    [Fact]
    public async Task SpeakUtteranceReply_Text_Complete_SynthesisesAccumulatedText()
    {
        Say(_speaker, "hola ", ReplyContentType.Text, false);
        Say(_speaker, "mundo", ReplyContentType.Text, true);

        _tts.Verify(t => t.SynthesizeAsync("hola mundo", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SpeakUtteranceReply_StreamComplete_SynthesisesAccumulatedText()
    {
        // As ReplyDispatcher.MapResponseUpdate streams: Text chunks never complete; completion is an
        // empty StreamComplete with no messageId.
        Say(_speaker, "hola ", ReplyContentType.Text, false);
        Say(_speaker, "mundo", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        _tts.Verify(t => t.SynthesizeAsync("hola mundo", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SpeakUtteranceReply_Error_SpeaksErrorPrefix()
    {
        Say(_speaker, "boom", ReplyContentType.Error, true);
        _tts.Verify(t => t.SynthesizeAsync(
            It.Is<string>(s => s.Contains("boom")), It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // A refusal is English prose meant for a screen, noise in the Spanish voice; voice says each
    // refusal it knows in its own words, anything else as an error.
    [Fact]
    public void SpeakUtteranceReply_ARefusalItKnows_IsSpokenInItsOwnWords_NotAsAnError()
    {
        Say(_speaker, RefusalAnswers.NoVoiceAgent, ReplyContentType.Error, true);

        _tts.Verify(t => t.SynthesizeAsync(
            It.Is<string>(s => s.Contains("agente de voz") && !s.Contains("error") && !s.Contains("voice agent")),
            It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void EveryRefusalTheAgentAnswers_HasAVoiceOfItsOwn()
    {
        RefusalAnswers.All.Where(answer => !SpokenRefusals.TryRender(answer, out _)).ShouldBeEmpty();
    }

    [Fact]
    public async Task SpeakUtteranceReply_Error_FlaggedComplete_EndsTheStreamSoTheTurnResolves()
    {
        // An error flagged complete ends the stream as StreamComplete does; otherwise
        // FollowUpConversation waits out the ~120 s reply timeout with the mic shut.
        _session.Turn.Reset();
        var turn = _session.Turn.AwaitSpoken();

        Say(_speaker, "boom", ReplyContentType.Error, true);

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);

        var spoke = await turn.WaitAsync(TimeSpan.FromSeconds(2));
        await run.StopAsync(pump);

        spoke.ShouldBeTrue(); // the error reached the satellite, so the turn was spoken
    }

    [Fact]
    public async Task SpeakUtteranceReply_TextFlaggedComplete_EndsTheStreamSoTheTurnResolves()
    {
        // The same for a text chunk flagged complete: the defensive branch for a transport that sends one.
        _session.Turn.Reset();
        var turn = _session.Turn.AwaitSpoken();

        Say(_speaker, "hola mundo", ReplyContentType.Text, true);

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);

        var spoke = await turn.WaitAsync(TimeSpan.FromSeconds(2));
        await run.StopAsync(pump);

        spoke.ShouldBeTrue();
    }

    [Fact]
    public async Task SpeakUtteranceReply_PartialTextThenError_SpeaksPartialAndErrorOnceInOrder()
    {
        // A faulted run as ChatMonitor emits it: Text, Error (not complete), StreamComplete. Partial
        // and error are one utterance, in order, as Telegram flushes on error.
        Say(_speaker, "El tiempo es", ReplyContentType.Text, false);
        Say(_speaker, "boom", ReplyContentType.Error, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        _tts.Verify(t => t.SynthesizeAsync(
            It.Is<string>(s => s.Contains("El tiempo es") && s.Contains("boom")
                && s.IndexOf("El tiempo es", StringComparison.Ordinal) < s.IndexOf("boom", StringComparison.Ordinal)),
            It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SpeakUtteranceReply_Reasoning_DoesNothing()
    {
        Say(_speaker, "thinking", ReplyContentType.Reasoning, false);
        _tts.VerifyNoOtherCalls();
    }
}
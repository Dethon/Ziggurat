using System.Text.Json.Nodes;
using Domain.Channels;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;
using Infrastructure.Voice.Endpointing;
using Mcp.Hosting;
using McpChannelVoice.Services;
using McpChannelVoice.Services.LocalCommands;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Mcp.Hosting;
using Tests.Unit.McpChannelVoice;
using Tests.Unit.WebChat.Client.Fixtures;

namespace Tests.Integration.McpChannelVoice;

// The only proof that multi-satellite wake arbitration works over a real socket with two real
// satellite connections: every other test in the feature drives the arbiter with hand-built
// objects. Real TimeProvider, real TCP, short windows — the whole point is the scheduler and the
// wire, so a FakeTimeProvider here would test nothing these tests exist to test.
public class WakeArbitrationHostTests
{
    private const int ArbitrationWindowMs = 300;
    private const int ReplyTimeoutMs = 500;
    // 1600 samples of 16 kHz mono S16LE = 100 ms per chunk, matching the satellite's frame size
    // closely enough that the gate's audio-domain arithmetic lands on round numbers.
    private const int ChunkBytes = 3200;

    // A bound for a frame that comes in about a second: beside a second full suite the first one once took
    // past ten. A wait that fails says what the hub logged (a dropped link is a warning there, and the fake
    // satellite takes one connection, so the reconnect would go unanswered).
    private static readonly TimeSpan _wireTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task CoincidentWakes_OneDispatch_LoserGetsPauseSatellite()
    {
        await using var satA = new FakeSatelliteServer();
        await using var satB = new FakeSatelliteServer();
        var hub = BuildHub(satA, satB);

        await hub.Host.StartAsync(CancellationToken.None);
        try
        {
            await satA.AcceptAsync();
            await satB.AcceptAsync();
            await HeardAsync(hub, satA, "run-satellite");
            await HeardAsync(hub, satB, "run-satellite");

            // Both hear the same utterance inside the arbitration window; A's mic is closer.
            await satA.SendAsync(RunPipeline(wakeRms: 900));
            await satB.SendAsync(RunPipeline(wakeRms: 200));
            await StreamSpeechAsync(satA);
            await StreamSpeechAsync(satB);

            // The decision lands while both captures are still open — which is what happens in the
            // field, where the arbitration window closes long before anyone stops talking.
            await HeardAsync(hub, satB, "pause-satellite");

            // Both satellites now finish the utterance. B keeps streaming deliberately: a suppressed
            // satellite must be unable to dispatch even if its audio keeps arriving, otherwise this
            // test's "exactly one message" would only be measuring that B was never asked to finish.
            await StreamTrailingSilenceAsync(satA);
            await StreamTrailingSilenceAsync(satB);

            // A's turn ends on the reply-handshake timeout (nothing replies in this harness), which
            // is the last thing to happen on either connection — so B has had every chance to
            // dispatch by the time the counts below are read.
            await HeardAsync(hub, satA, "transcript");

            satB.CountOf("transcript").ShouldBe(0); // suppression is silent: no done cue on the loser
            satA.CountOf("pause-satellite").ShouldBe(0);

            hub.Emitter.Received().Count.ShouldBe(1);
            hub.Emitter.Received()[0].SatelliteId.ShouldBe("a");
            hub.Emitter.Received()[0].Content.ShouldBe("hola");

            // Pins WHY B went quiet. Without this the assertions above would also pass if B had lost
            // to Rule B (leak) or simply stalled; only Rule A's loudness comparison reports this.
            var suppressed = hub.Metrics.VoiceEvents
                .Single(e => e.Metric == VoiceMetric.WakeSuppressed);
            suppressed.SatelliteId.ShouldBe("b");
            suppressed.Outcome.ShouldBe("lost_loudness");
            suppressed.WakeRms.ShouldBe(200);
        }
        finally
        {
            await hub.Host.StopAsync(CancellationToken.None);
        }
    }

    // The steal is decided inside 300 ms windows on the real clock, against a capture A holds open
    // only as long as its audio keeps coming: beside a second suite, A's capture had ended before B
    // claimed, B took a free turn, and A was never paused. So the steal is the best of a few —
    // an arbiter that never steals misses on all of them.
    [Fact]
    public async Task WakeDuringAnotherSatellitesOpenCapture_MuchLouder_StealsTheTurn()
    {
        (await LatencyBudget.HoldsOnceAsync(StealAttemptAsync))
            .ShouldBeTrue("no louder wake stole the turn from a capture still open");
    }

    private static async Task<bool> StealAttemptAsync()
    {
        await using var satA = new FakeSatelliteServer();
        await using var satB = new FakeSatelliteServer();
        var hub = BuildHub(satA, satB);

        await hub.Host.StartAsync(CancellationToken.None);
        try
        {
            await satA.AcceptAsync();
            await satB.AcceptAsync();
            await HeardAsync(hub, satA, "run-satellite");
            await HeardAsync(hub, satB, "run-satellite");

            // A wakes alone and starts talking, then holds the capture open (no trailing silence).
            await satA.SendAsync(RunPipeline(wakeRms: 600));
            await StreamSpeechAsync(satA);

            // A's own arbitration window must close before B claims, or B joins it and the outcome
            // below would be Rule A (loudest of two claims), not the Rule B steal this test exists
            // to pin. This used to sleep three window-lengths and hope; the arbiter is asked instead,
            // so the separation is the state it reports rather than a margin that a loaded machine
            // can spend before the window has run.
            // Both halves, in order: the claim has to be taken up before its closing means anything,
            // or this returns instantly on a window that has not opened yet and B joins it after all.
            await Eventually.Until(
                () => hub.Arbiter.IsDeciding, "A's claim to open an arbitration window");
            await Eventually.Until(
                () => !hub.Arbiter.IsDeciding, "A's solo arbitration window to close");

            // A is still mid-sentence when B wakes. Streaming this burst immediately before B's
            // claim is what keeps the test robust: Rule B needs a speech onset inside the
            // reconstructed wake-word span, and an onset anchored to B's claim stays inside it
            // however far the delay above overshoots.
            await StreamSpeechAsync(satA);
            await satB.SendAsync(RunPipeline(wakeRms: 20_000));
            await StreamSpeechAsync(satB);

            try
            {
                await HeardAsync(hub, satA, "pause-satellite");
            }
            catch (TimeoutException)
            {
                return false;
            }

            await StreamTrailingSilenceAsync(satB);
            await HeardAsync(hub, satB, "transcript");

            satB.CountOf("pause-satellite").ShouldBe(0); // the challenger keeps its turn
            satA.CountOf("transcript").ShouldBe(0);      // the robbed holder is silenced, not done-cued

            hub.Emitter.Received().Count.ShouldBe(1);
            hub.Emitter.Received()[0].SatelliteId.ShouldBe("b");

            // The discriminator: a Rule A loss would report WakeSuppressed/lost_loudness against A.
            // Only the steal path publishes WakeHandoff, and only it names the displaced holder.
            var handoff = hub.Metrics.VoiceEvents.Single(e => e.Metric == VoiceMetric.WakeHandoff);
            handoff.SatelliteId.ShouldBe("b");
            handoff.Outcome.ShouldBe("a");
            hub.Metrics.VoiceEvents.ShouldNotContain(e => e.Metric == VoiceMetric.WakeSuppressed);
            return true;
        }
        finally
        {
            await hub.Host.StopAsync(CancellationToken.None);
        }
    }

    private sealed record Hub(
        WyomingSatelliteHost Host, ChannelInboxProbe Emitter, RecordingMetrics Metrics,
        WakeArbiter Arbiter, RecordingLogger<WyomingSatelliteHost> Log);

    private static async Task HeardAsync(Hub hub, FakeSatelliteServer satellite, string type)
    {
        try
        {
            await satellite.WaitForEventAsync(type, _wireTimeout);
        }
        catch (TimeoutException failure)
        {
            var logged = hub.Log.Entries.Select(e => $"{e.Level} {e.Message} {e.Exception?.GetType().Name} {e.Exception?.Message}");
            throw new TimeoutException($"{failure.Message}\nThe hub logged:\n  {string.Join("\n  ", logged)}", failure);
        }
    }

    // Gate resolution and the per-satellite room-noise memory live in one place now, so a test
    // builds the same factory the process would rather than assembling a tracker of its own.
    private static SilenceGateFactory Gates(VoiceSettings voice, WyomingClientSettings wyoming) =>
        new(voice, wyoming, TimeProvider.System);

    private static Hub BuildHub(FakeSatelliteServer satA, FakeSatelliteServer satB)
    {
        var voiceSettings = new VoiceSettings
        {
            AgentId = "mycroft",
            Satellites = new Dictionary<string, SatelliteConfig>
            {
                ["a"] = new() { Identity = "household", Room = "A", Address = satA.Address },
                ["b"] = new() { Identity = "household", Room = "B", Address = satB.Address }
            },
            WyomingClient = new WyomingClientSettings
            {
                ReconnectDelaySeconds = 1,
                SilenceRmsThreshold = 500,
                TrailingSilenceMs = 200,
                MaxUtteranceMs = 30_000,
                MinSpeechMs = 80
            },
            FollowUp = new FollowUpSettings { Enabled = true, ReplyTimeoutMs = ReplyTimeoutMs },
            Arbitration = new ArbitrationSettings { WindowMs = ArbitrationWindowMs }
        };

        var emitter = new ChannelInboxProbe("voice", DeliveryPolicy.Broadcast);
        var metrics = new RecordingMetrics();
        var factory = new FakeTopicMinter();

        var manager = new VoiceConversationManager(
            factory, new ReplyTextAccumulator(), TimeProvider.System,
            TimeSpan.FromMinutes(5), NullLogger<VoiceConversationManager>.Instance);
        var dispatcher = new TranscriptDispatcher(
            emitter.Emitter, new FakeAccountResolver(), metrics, manager, new LocalCommandDispatcher(new VoiceCommandMatcher(new CommandSettings()), [new SpeakerVolumeCommandHandler()]), new ReplyTextAccumulator(), -1.0, 0.6, -1.4, 2000, TimeProvider.System,
            NullLogger<TranscriptDispatcher>.Instance);
        var arbiter = new WakeArbiter(
            voiceSettings.Arbitration, manager, metrics, TimeProvider.System,
            NullLogger<WakeArbiter>.Instance);

        var log = new RecordingLogger<WyomingSatelliteHost>();
        var host = new WyomingSatelliteHost(
            voiceSettings.WyomingClient,
            voiceSettings,
            new SatelliteRegistry(voiceSettings.Satellites),
            new SatelliteSessionRegistry(),
            manager,
            new FixedSpeechToText(),
            dispatcher,
            new ActiveAlertRegistry(),
            metrics,
            TimeProvider.System,
            arbiter,
            Gates(voiceSettings, voiceSettings.WyomingClient),
            log);

        return new Hub(host, emitter, metrics, arbiter, log);
    }

    // A silent lead-in frame then three loud ones: real captures open on the ambient gap left by
    // wake-detection latency, and the AdaptiveLevelTracker needs that frame to seed its noise floor
    // before anything can classify as speech (it seeds from the first real audio, so an opening
    // burst would become its own floor and never latch).
    private static async Task StreamSpeechAsync(FakeSatelliteServer satellite)
    {
        await satellite.SendAsync(AudioChunkEvent(0));
        foreach (var _ in Enumerable.Range(0, 3))
        {
            await satellite.SendAsync(AudioChunkEvent(3000));
        }
    }

    // 400 ms of silence, twice the configured trailing-silence endpoint.
    private static async Task StreamTrailingSilenceAsync(FakeSatelliteServer satellite)
    {
        foreach (var _ in Enumerable.Range(0, 4))
        {
            await satellite.SendAsync(AudioChunkEvent(0));
        }
    }

    private static WyomingEvent RunPipeline(double wakeRms) =>
        WyomingEvent.Header("run-pipeline", new JsonObject
        {
            ["source"] = "wake",
            ["wake_rms"] = wakeRms,
            ["wake_score"] = 0.9
        });

    private static WyomingEvent AudioChunkEvent(short amplitude)
    {
        var bytes = new byte[ChunkBytes];
        foreach (var i in Enumerable.Range(0, ChunkBytes / 2))
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 2), amplitude);
        }
        return WyomingEvent.WithPayload("audio-chunk",
            new JsonObject { ["rate"] = 16_000, ["width"] = 2, ["channels"] = 1 }, bytes);
    }

    private sealed class FixedSpeechToText : ISpeechToText
    {
        public async Task<TranscriptionResult> TranscribeAsync(
            IAsyncEnumerable<AudioChunk> audio, TranscriptionOptions options, CancellationToken ct)
        {
            await foreach (var _ in audio.WithCancellation(ct))
            { }
            return new TranscriptionResult { Text = "hola", Language = "es", Confidence = 0.9 };
        }
    }


    private sealed class RecordingMetrics : IMetricsPublisher
    {
        private readonly List<VoiceEvent> _events = [];
        private readonly Lock _gate = new();

        public IReadOnlyList<VoiceEvent> VoiceEvents
        {
            get
            {
                lock (_gate)
                {
                    return _events.ToArray();
                }
            }
        }

        public void Publish(MetricEvent metricEvent)
        {
            if (metricEvent is VoiceEvent voice)
            {
                lock (_gate)
                {
                    _events.Add(voice);
                }
            }
        }
    }
}
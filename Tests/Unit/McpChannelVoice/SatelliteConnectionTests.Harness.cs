using System.Text.Json.Nodes;
using System.Threading.Channels;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using Mcp.Hosting;
using McpChannelVoice.Services;
using McpChannelVoice.Services.LocalCommands;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Services.Tts;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Unit.Mcp.Hosting;

namespace Tests.Unit.McpChannelVoice;

public partial class SatelliteConnectionTests
{
    private sealed class Harness
    {
        public WyomingClientSettings Wyoming = new()
        {
            ReconnectDelaySeconds = 1,
            SilenceRmsThreshold = 500,
            TrailingSilenceMs = 200,
            MaxUtteranceMs = 3000,
            MinSpeechMs = 100
        };
        public VoiceSettings Voice = new()
        {
            AgentId = "mycroft",
            FollowUp = new FollowUpSettings { Enabled = false }
        };
        public SatelliteConfig Config = new()
        {
            Identity = "household",
            Room = "Kitchen",
            WakeWord = "hey_jarvis"
        };
        public string TranscriptText = "hola";
        public ISpeakerVerifier? Verifier;
        public FakeAccountResolver Accounts = new();
        public readonly WarmedSpeech Speech = new();
        public readonly PrimedPrompts Prompts = new();
        // A conversation's first turn (the usual one-shot command) is a create_conversation round
        // trip to the agent; exaggerated by a test that needs the gap unambiguous.
        public TimeSpan CreateConversationDelay = TimeSpan.Zero;
        // Runs on the connection's own writer, so a test can park a write as a dead socket does.
        public Func<WyomingEvent, CancellationToken, Task>? WriteHook;

        public readonly ActiveAlertRegistry Alerts = new();
        public readonly SatelliteSessionRegistry Sessions = new();
        public readonly ChannelInboxProbe Emitter = new("voice", DeliveryPolicy.Broadcast);
        public readonly List<VoiceEvent> Published = [];
        public readonly Channel<WyomingEvent> Inbound = Channel.CreateUnbounded<WyomingEvent>();
        public int ChunksTranscribed;
        // Each decode's chunk count, in the order the decodes finished.
        public readonly List<int> Decodes = [];
        // Names a decode's text by its chunk count, telling which audio a transcript came from.
        public Func<int, string>? TranscriptFor;
        public ITseExtractorClient Extractor = new Mock<ITseExtractorClient>().Object;
        public long SttFinishedAt;
        public TranscriptionOptions? SttOptions;
        public Mock<ISpeechToText> Stt = null!;
        public WakeArbiter Arbiter = null!;

        private readonly List<WyomingEvent> _written = [];

        public SatelliteConnection Build(string id = "kitchen-01")
        {
            var publisher = new Mock<IMetricsPublisher>();
            publisher.Setup(p => p.Publish(It.IsAny<MetricEvent>()))
                .Callback<MetricEvent>(evt =>
                {
                    if (evt is VoiceEvent voiceEvent)
                    {
                        lock (Published)
                        { Published.Add(voiceEvent); }
                    }
                });

            var factory = new Mock<ITopicMinter>();
            factory.Setup(f => f.MintAsync(
                    It.IsAny<TopicMintRequest>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    if (CreateConversationDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(CreateConversationDelay);
                    }
                    return new TopicMinted("topic-x", ConversationIdGenerator.CreateFor("topic-x").ConversationId);
                });
            var manager = new VoiceConversationManager(
                factory.Object, new ReplyTextAccumulator(), new FakeTimeProvider(DateTimeOffset.UtcNow),
                TimeSpan.FromMinutes(5), NullLogger<VoiceConversationManager>.Instance);

            Stt = new Mock<ISpeechToText>();
            Stt.Setup(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(),
                                             It.IsAny<TranscriptionOptions>(),
                                             It.IsAny<CancellationToken>()))
                .Returns<IAsyncEnumerable<AudioChunk>, TranscriptionOptions, CancellationToken>(
                    async (audio, options, token) =>
                    {
                        SttOptions = options;
                        var count = 0;
                        await foreach (var chunk in audio.WithCancellation(token))
                        {
                            Interlocked.Increment(ref ChunksTranscribed);
                            count++;
                        }
                        SttFinishedAt = TimeProvider.System.GetTimestamp();
                        lock (Decodes)
                        { Decodes.Add(count); }
                        return new TranscriptionResult
                        {
                            Text = TranscriptFor?.Invoke(count) ?? TranscriptText,
                            Language = "es",
                            Confidence = TranscriptText.Length == 0 ? 0.0 : 0.9
                        };
                    });

            var dispatcher = new TranscriptDispatcher(
                Emitter.Emitter, Accounts, publisher.Object, manager,
                new LocalCommandDispatcher(
                    new VoiceCommandMatcher(new CommandSettings()), [new SpeakerVolumeCommandHandler()]),
                new ReplyTextAccumulator(),
                -1.0, 0.6, -1.4, 2000, TimeProvider.System, NullLogger<TranscriptDispatcher>.Instance);

            // Arbitration no-ops below two registered handles, so a default instance changes nothing here.
            Arbiter = new WakeArbiter(new ArbitrationSettings(), manager, publisher.Object,
                TimeProvider.System, NullLogger<WakeArbiter>.Instance);

            var host = new WyomingSatelliteHost(
                Wyoming, Voice,
                new SatelliteRegistry(new Dictionary<string, SatelliteConfig> { [id] = Config }),
                Sessions, manager, Stt.Object, dispatcher, Alerts, publisher.Object,
                TimeProvider.System, Arbiter,
                new SilenceGateFactory(Voice, Wyoming, TimeProvider.System),
                NullLogger<WyomingSatelliteHost>.Instance,
                Verifier is null
                    ? null
                    : new CaptureListener(
                        Verifier, Extractor, Voice,
                        new TseAuditTrail(null, 0, TimeProvider.System, NullLogger<TseAuditTrail>.Instance),
                        publisher.Object, NullLogger<CaptureListener>.Instance),
                new SpeechWarmUp(Speech, Voice.Tts, NullLogger<SpeechWarmUp>.Instance),
                new PromptWarmUp(Accounts, Prompts, Voice, NullLogger<PromptWarmUp>.Instance));

            return host.CreateConnection(id, Config, WriteAsync);
        }

        public int[] DecodedChunkCounts()
        {
            lock (Decodes)
            { return Decodes.ToArray(); }
        }

        private async Task WriteAsync(WyomingEvent evt, CancellationToken ct)
        {
            lock (_written)
            { _written.Add(evt); }
            if (WriteHook is { } hook)
            {
                await hook(evt, ct);
            }
        }

        public IAsyncEnumerable<WyomingEvent> Events => Inbound.Reader.ReadAllAsync();

        public void Send(WyomingEvent evt) => Inbound.Writer.TryWrite(evt);

        public void SendWake(JsonObject? data = null) =>
            Send(WyomingEvent.Header("run-pipeline", data ?? []));

        public void SendAudio(short level, int chunks)
        {
            var format = new JsonObject { ["rate"] = 16_000, ["width"] = 2, ["channels"] = 1 };
            foreach (var _ in Enumerable.Range(0, chunks))
            {
                Send(WyomingEvent.WithPayload("audio-chunk", format.DeepClone().AsObject(), Pcm(level)));
            }
        }

        public void DropLink() => Inbound.Writer.TryComplete();

        public IReadOnlyList<WyomingEvent> WrittenOfType(string type)
        {
            lock (_written)
            { return _written.Where(e => e.Type == type).ToList(); }
        }

        public VoiceEvent[] PublishedOf(VoiceMetric metric)
        {
            lock (Published)
            { return Published.Where(e => e.Metric == metric).ToArray(); }
        }
    }

    private sealed class RejectingVerifier : ISpeakerVerifier
    {
        public Task<SpeakerVerification> VerifyAsync(
            IReadOnlyList<AudioChunk> speechAudio, long speechMs, SatelliteConfig config, CancellationToken ct,
            bool enforceMinSpeech = true) =>
            Task.FromResult(new SpeakerVerification(SpeakerDecision.Rejected, 0.12, null));

        public Task<SpeakerVerification> VerifyExtractedAsync(
            IReadOnlyList<ExtractedVoice> voices, long speechMs, SatelliteConfig config, CancellationToken ct) =>
            Stranger();

        public bool Skips(long speechMs, SatelliteConfig config, bool enforceMinSpeech = true) => false;
    }

    private sealed class IdentifyingVerifier(string name) : ISpeakerVerifier
    {
        public Task<SpeakerVerification> VerifyAsync(
            IReadOnlyList<AudioChunk> speechAudio, long speechMs, SatelliteConfig config, CancellationToken ct,
            bool enforceMinSpeech = true) =>
            Task.FromResult(new SpeakerVerification(SpeakerDecision.Accepted, 0.91, name, name));

        public Task<SpeakerVerification> VerifyExtractedAsync(
            IReadOnlyList<ExtractedVoice> voices, long speechMs, SatelliteConfig config, CancellationToken ct) =>
            Task.FromResult(new SpeakerVerification(SpeakerDecision.Accepted, 0.91, name, name));

        public bool Skips(long speechMs, SatelliteConfig config, bool enforceMinSpeech = true) => false;
    }

    // Answers each check, in order, with what it is told, and keeps what it was given to check. The real
    // verifier's short-utterance skip applies.
    private sealed class ScriptedVerifier(
        long minSpeechMs, params Func<Task<SpeakerVerification>>[] answers) : ISpeakerVerifier
    {
        private readonly List<int> _checked = [];

        // What it makes of voices taken out of a loud room's capture, one by one.
        public Func<Task<SpeakerVerification>> Alone { get; init; } = Fran;

        // The length of each check's audio, in chunks.
        public int[] Checked()
        {
            lock (_checked)
            { return _checked.ToArray(); }
        }

        public Task<SpeakerVerification> VerifyAsync(
            IReadOnlyList<AudioChunk> speechAudio, long speechMs, SatelliteConfig config, CancellationToken ct,
            bool enforceMinSpeech = true)
        {
            if (Skips(speechMs, config, enforceMinSpeech))
            {
                return Task.FromResult(new SpeakerVerification(SpeakerDecision.Skipped));
            }

            lock (_checked)
            {
                _checked.Add(speechAudio.Count);
                return answers[Math.Min(_checked.Count, answers.Length) - 1]();
            }
        }

        public Task<SpeakerVerification> VerifyExtractedAsync(
            IReadOnlyList<ExtractedVoice> voices, long speechMs, SatelliteConfig config, CancellationToken ct) =>
            Alone();

        public bool Skips(long speechMs, SatelliteConfig config, bool enforceMinSpeech = true) =>
            enforceMinSpeech && speechMs < minSpeechMs;
    }

    private static Task<SpeakerVerification> Fran() =>
        Task.FromResult(new SpeakerVerification(SpeakerDecision.Accepted, 0.91, "fran", "fran"));

    private static Task<SpeakerVerification> Stranger() =>
        Task.FromResult(new SpeakerVerification(SpeakerDecision.Rejected, 0.213));

    // The real SpeakerVerifier's short-utterance skip, with the peak PCM sample standing in for the
    // enrolled voice: a test picks Accepted or Rejected by the tone it streams.
    private sealed class GatedToneVerifier(long minSpeechMs, short knownSample) : ISpeakerVerifier
    {
        public Task<SpeakerVerification> VerifyAsync(
            IReadOnlyList<AudioChunk> speechAudio, long speechMs, SatelliteConfig config, CancellationToken ct,
            bool enforceMinSpeech = true)
        {
            if (Skips(speechMs, config, enforceMinSpeech))
            {
                return Task.FromResult(new SpeakerVerification(SpeakerDecision.Skipped));
            }
            return Task.FromResult(PeakSample(speechAudio) == knownSample
                ? new SpeakerVerification(SpeakerDecision.Accepted, 0.91, "fran", "fran")
                : new SpeakerVerification(SpeakerDecision.Rejected, 0.213, null));
        }

        public Task<SpeakerVerification> VerifyExtractedAsync(
            IReadOnlyList<ExtractedVoice> voices, long speechMs, SatelliteConfig config, CancellationToken ct) =>
            Stranger();

        public bool Skips(long speechMs, SatelliteConfig config, bool enforceMinSpeech = true) =>
            enforceMinSpeech && speechMs < minSpeechMs;

        private static short PeakSample(IReadOnlyList<AudioChunk> chunks)
        {
            short peak = 0;
            foreach (var chunk in chunks)
            {
                var span = chunk.Data.Span;
                for (var i = 0; i + 1 < span.Length; i += 2)
                {
                    var sample = (short)(span[i] | (span[i + 1] << 8));
                    if (Math.Abs((int)sample) > Math.Abs((int)peak))
                    { peak = sample; }
                }
            }
            return peak;
        }
    }
}
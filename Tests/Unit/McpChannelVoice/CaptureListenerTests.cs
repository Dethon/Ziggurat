using System.Text.Json;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

public sealed class CaptureListenerTests : IDisposable
{
    private const long LongEnough = 2000;
    private const long TooShort = 500;

    private readonly string _auditDir = Path.Combine(Path.GetTempPath(), $"tse-audit-listener-{Guid.NewGuid():N}");
    private readonly RecordingMetricsPublisher _metrics = new();
    private readonly StubExtractor _extractor = new();
    private readonly StubVerifier _verifier = new();

    public void Dispose()
    {
        if (Directory.Exists(_auditDir))
        {
            Directory.Delete(_auditDir, recursive: true);
        }
    }

    // Says who it is asked to compare, and answers as each test scripts.
    private sealed class StubVerifier : ISpeakerVerifier
    {
        public SpeakerVerification AsHeard = new(SpeakerDecision.Accepted, 0.8, "bob", "bob");
        public SpeakerVerification Alone = new(SpeakerDecision.Accepted, 0.7, "alice", "alice");
        public IReadOnlyList<AudioChunk>? HeardAudio;

        public Task<SpeakerVerification> VerifyAsync(
            IReadOnlyList<AudioChunk> captureAudio, long speechMs, SatelliteConfig config, CancellationToken ct,
            bool enforceMinSpeech = true)
        {
            HeardAudio = captureAudio;
            return Task.FromResult(
                Skips(speechMs, config, enforceMinSpeech) ? new SpeakerVerification(SpeakerDecision.Skipped) : AsHeard);
        }

        public Task<SpeakerVerification> VerifyExtractedAsync(
            IReadOnlyList<ExtractedVoice> voices, long speechMs, SatelliteConfig config, CancellationToken ct) =>
            Task.FromResult(Alone);

        public bool Skips(long speechMs, SatelliteConfig config, bool enforceMinSpeech = true) =>
            enforceMinSpeech && speechMs < 800;
    }

    private sealed class StubExtractor : ITseExtractorClient
    {
        public TseExtractReply Reply = new([Voice("bob", 7), Voice("alice", 9)]);
        public readonly List<(byte[] Wav, string Satellite)> Asked = [];

        public Task<TseExtractReply> ExtractAsync(byte[] recordingWav, string satellite, CancellationToken ct)
        {
            Asked.Add((recordingWav, satellite));
            return Task.FromResult(Reply);
        }
    }

    // 100 ms a chunk, each told apart by its one repeated byte.
    private static AudioChunk Chunk(byte mark) =>
        new() { Data = Enumerable.Repeat(mark, 3200).ToArray(), Format = AudioFormat.WyomingStandard };

    private static IReadOnlyList<AudioChunk> Audio(params byte[] marks) => [.. marks.Select(Chunk)];

    private static byte[] Marks(IEnumerable<AudioChunk> audio) => [.. audio.Select(c => c.Data.Span[0])];

    // What the sidecar sends: one run of audio, five chunks of the capture's long.
    private static ExtractedVoice Voice(string speaker, byte mark) =>
        new(speaker, new AudioChunk { Data = Enumerable.Repeat(mark, 16_000).ToArray(), Format = AudioFormat.WyomingStandard }, LevelDb: -3);

    private static CaptureStats Stats(double floorRms, long speechMs = LongEnough, long trailingSilenceMs = 0) =>
        new(3000, floorRms, speechMs, null, TrailingSilenceMs: trailingSilenceMs);

    private static SatelliteSession Session(TseOverrides? tse = null, bool? verified = null) =>
        new("kitchen-01", new SatelliteConfig
        {
            Identity = "household",
            Room = "Kitchen",
            Tse = tse,
            Verification = new VerificationOverrides { Enabled = verified }
        });

    private CaptureListener Listener(TseMode mode = TseMode.Auto) => new(
        _verifier, _extractor,
        new VoiceSettings
        {
            Tse = new TseSettings { Mode = mode, NoiseFloorThreshold = 200 },
            SpeakerVerification = new SpeakerVerificationSettings { Enabled = true }
        },
        new TseAuditTrail(_auditDir, 10, new FakeTimeProvider(), NullLogger<TseAuditTrail>.Instance),
        _metrics, NullLogger<CaptureListener>.Instance);

    [Fact]
    public async Task InAQuietRoom_TheSpeakerIsToldFromTheCaptureItself_AndItIsWrittenDownAsHeard()
    {
        var heard = await Listener().HearAsync(Session(), Audio(1, 2, 3), Stats(floorRms: 199), default);

        heard.ShouldBe(new HeardCapture(_verifier.AsHeard));
        _extractor.Asked.ShouldBeEmpty();
    }

    // The whole point of the order: the capture as it came would have been called bob's, or a stranger's and dropped.
    [Fact]
    public async Task InALoudRoom_TheSpeakerIsToldFromTheVoicesAlone_AndTheirsIsWrittenDown()
    {
        var heard = await Listener().HearAsync(Session(), Audio(1, 2, 3, 4, 5), Stats(floorRms: 200), default);

        heard.Speaker.ShouldBe(_verifier.Alone);
        Marks(heard.Extracted!).ShouldBe([9, 9, 9, 9, 9]);
        _verifier.HeardAudio.ShouldBeNull();
        var (wav, satellite) = _extractor.Asked.ShouldHaveSingleItem();
        satellite.ShouldBe("kitchen-01");
        WavCodec.Decode(wav).Data.Length.ShouldBe(5 * 3200);
    }

    // Whisper's own segmenting measures the room from frames: given one, it takes the speech for the room and
    // writes nothing down.
    [Fact]
    public async Task AVoiceAlone_KeepsTheCapturesFrames()
    {
        _extractor.Reply = new TseExtractReply([Voice("alice", 9) with
        {
            Audio = new AudioChunk { Data = new byte[7000], Format = AudioFormat.WyomingStandard }
        }]);

        var heard = await Listener().HearAsync(Session(), Audio(1, 2, 3, 4, 5), Stats(floorRms: 900), default);

        heard.Extracted!.Select(c => c.Data.Length).ShouldBe([3200, 3200, 600]);
    }

    [Theory]
    [InlineData(TseMode.Off, 900, false)]
    [InlineData(TseMode.Auto, 100, false)]
    [InlineData(TseMode.Auto, 900, true)]
    [InlineData(TseMode.Always, 0, true)]
    public void ExtractsFrom_FollowsTheModeAndTheRoom(TseMode mode, double floorRms, bool extracts) =>
        Listener(mode).ExtractsFrom(Stats(floorRms), Session().Config).ShouldBe(extracts);

    [Theory]
    [InlineData(100, 150, true)]
    [InlineData(1000, 900, false)]
    public void ExtractsFrom_ARoomsOwnThresholdDecides(double threshold, double floorRms, bool extracts) =>
        Listener().ExtractsFrom(
            Stats(floorRms), Session(new TseOverrides { NoiseFloorThreshold = threshold }).Config).ShouldBe(extracts);

    // A box short of memory swaps the extractor out between two commands hours apart, and the first pays for it.
    [Theory]
    [InlineData(900, true)]
    [InlineData(20, false)]
    public void AWakeInALoudRoom_HasTheExtractorReadBackAhead_ApartFromTheTurnsOwnQuestions(double roomRms, bool warmed)
    {
        Listener().WarmUp(Session(), roomRms);

        _extractor.Asked.Select(a => a.Satellite).ShouldBe(warmed ? ["kitchen-01:warm-up"] : []);
        _metrics.Published.ShouldBeEmpty();
    }

    // With nobody's voice checked there is nobody to choose among the voices by.
    [Fact]
    public async Task WhereNobodysVoiceIsChecked_NothingIsExtracted()
    {
        await Listener().HearAsync(Session(verified: false), Audio(1), Stats(floorRms: 900), default);

        _extractor.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task InALoudRoom_AVoiceThatIsNobodys_IsRejected()
    {
        _verifier.Alone = new SpeakerVerification(SpeakerDecision.Rejected, 0.1, "alice");

        var heard = await Listener().HearAsync(Session(), Audio(1), Stats(floorRms: 900), default);

        heard.Speaker.Decision.ShouldBe(SpeakerDecision.Rejected);
        heard.Extracted.ShouldBeNull();
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("unavailable")]
    [InlineData("malformed")]
    public async Task WithNoVoicesToBeHad_TheCaptureIsJudgedAndWrittenDownAsHeard(string failure)
    {
        _extractor.Reply = TseExtractReply.Failed(failure);
        var listener = Listener();

        var heard = await listener.HearAsync(Session(), Audio(1, 2), Stats(floorRms: 900), default);
        listener.Report(Session(), Stats(floorRms: 900), heard);

        heard.Speaker.ShouldBe(_verifier.AsHeard);
        heard.Extracted.ShouldBeNull();
        var failed = _metrics.Published.OfType<VoiceEvent>().ShouldHaveSingleItem();
        (failed.Metric, failed.Outcome).ShouldBe((VoiceMetric.TseFailed, failure));
        Directory.Exists(_auditDir).ShouldBeFalse();
    }

    // A command too short to be refused for its voice is still taken for its speaker's where, alone, it is theirs.
    [Fact]
    public async Task InALoudRoom_ACommandTooShortToRefuse_IsItsSpeakersOrNobodys()
    {
        var recognised = await Listener().HearAsync(Session(), Audio(1), Stats(900, TooShort), default);
        _verifier.Alone = new SpeakerVerification(SpeakerDecision.Rejected, 0.1, "alice");
        var not = await Listener().HearAsync(Session(), Audio(1), Stats(900, TooShort), default);
        var followUp = await Listener().HearAsync(
            Session(), Audio(1), Stats(900, TooShort), default, enforceMinSpeech: false);

        recognised.Speaker.IdentifiedSpeaker.ShouldBe("alice");
        recognised.Extracted.ShouldNotBeNull();
        not.Speaker.ShouldBe(new SpeakerVerification(SpeakerDecision.Skipped));
        not.Extracted.ShouldBeNull();
        followUp.Speaker.Decision.ShouldBe(SpeakerDecision.Rejected);
    }

    // A hearing begun at a pause does not know yet whether its turn is a wake's or a follow-up's.
    [Fact]
    public async Task AHearingMadeAhead_IsWorthToATooShortWakeTurn_WhatItsOwnWouldBe()
    {
        var listener = Listener();
        var (quiet, loud) = (Stats(0, TooShort), Stats(900, TooShort));
        var inQuiet = await listener.HearAsync(Session(), Audio(1), quiet, default, enforceMinSpeech: false);
        var inNoise = await listener.HearAsync(Session(), Audio(1), loud, default, enforceMinSpeech: false);

        listener.ForTurn(inQuiet, quiet, Session().Config, enforceMinSpeech: true)
            .Speaker.ShouldBe(new SpeakerVerification(SpeakerDecision.Skipped));
        listener.ForTurn(inNoise, loud, Session().Config, enforceMinSpeech: true).ShouldBe(inNoise);
        listener.ForTurn(inQuiet, quiet, Session().Config, enforceMinSpeech: false).ShouldBe(inQuiet);
    }

    // So a capture is judged by the same audio at the pause it may end on and once it has.
    [Theory]
    [InlineData(100)]
    [InlineData(900)]
    public async Task TheSilenceAfterTheSpeech_IsNotListenedTo(double floorRms)
    {
        await Listener().HearAsync(
            Session(), Audio(1, 1, 1, 2, 3, 4, 5), Stats(floorRms, trailingSilenceMs: 400), default);

        var listenedTo = floorRms < 200
            ? Marks(_verifier.HeardAudio!)
            : Marks(WavCodec.Decode(_extractor.Asked.Single().Wav).Data.ToArray().Chunk(3200)
                .Select(c => new AudioChunk { Data = c, Format = AudioFormat.WyomingStandard }));
        listenedTo.ShouldBe([1, 1, 1, 2, 3]);
    }

    [Fact]
    public async Task Report_SaysWhatWasExtracted_AndKeepsItWhereAnAuditIsAskedFor()
    {
        var listener = Listener();
        var stats = Stats(floorRms: 900);

        var heard = await listener.HearAsync(Session(), Audio(1, 2), stats, default);
        _metrics.Published.ShouldBeEmpty();
        listener.Report(Session(), stats, heard);

        var events = _metrics.Published.OfType<VoiceEvent>().ToList();
        events.Select(e => e.Metric).ShouldBe([VoiceMetric.TseInvoked, VoiceMetric.TseLatencyMs]);
        events.ShouldAllBe(e => e.Speaker == "alice" && e.FloorRms == 900
            && e.SatelliteId == "kitchen-01" && e.Room == "Kitchen" && e.Identity == "household");
        var kept = Directory.GetDirectories(_auditDir).ShouldHaveSingleItem();
        WavCodec.Decode(File.ReadAllBytes(Path.Combine(kept, "mixture.wav"))).Data.Span[0].ShouldBe((byte)1);
        WavCodec.Decode(File.ReadAllBytes(Path.Combine(kept, "extracted.wav"))).Data.Span[0].ShouldBe((byte)9);
    }

    // What a room's bars are set by: the voices that were turned away as much as those let in.
    [Fact]
    public async Task Report_KeepsAVoiceThatWasRejected_WithItsScore()
    {
        _verifier.Alone = new SpeakerVerification(SpeakerDecision.Rejected, 0.21, "alice");
        var listener = Listener();

        listener.Report(
            Session(), Stats(900), await listener.HearAsync(Session(), Audio(1), Stats(900), default));

        var kept = Directory.GetDirectories(_auditDir).ShouldHaveSingleItem();
        var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(kept, "meta.json"))).RootElement;
        meta.GetProperty("decision").GetString().ShouldBe("Rejected");
        meta.GetProperty("similarity").GetDouble().ShouldBe(0.21);
    }

    [Theory]
    [InlineData(TseMode.Auto, true, "quiet")]
    [InlineData(TseMode.Auto, false, "no_speaker")]
    [InlineData(TseMode.Off, true, null)]
    public async Task Report_SaysWhyNothingWasExtracted_UnlessItNeverIs(TseMode mode, bool verified, string? outcome)
    {
        var listener = Listener(mode);
        var session = Session(verified: verified);

        listener.Report(session, Stats(10), await listener.HearAsync(session, Audio(1), Stats(10), default));

        _metrics.Published.OfType<VoiceEvent>().Select(e => (e.Metric, e.Outcome))
            .ShouldBe(outcome is null ? [] : [(VoiceMetric.TseSkipped, outcome)]);
    }
}
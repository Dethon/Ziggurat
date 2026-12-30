using System.Diagnostics;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services;

// Who spoke in a capture, and their voice without the rest of the room where the room was loud enough for that to
// have been taken away. Extracted is null where the capture is to be written down as it was heard.
public sealed record HeardCapture(SpeakerVerification Speaker, IReadOnlyList<AudioChunk>? Extracted = null)
{
    // Null where nothing was asked of the extractor.
    public ExtractionRun? Extraction { get; init; }
}

// Best is the voice that sounded most like its own person's, whether or not that was enough. Failure says why there
// were no voices to compare.
public sealed record ExtractionRun(long DurationMs, byte[] Recording, ExtractedVoice? Best = null, string? Failure = null);

// Listens to a finished (or paused) capture. In a quiet room its speaker is told from the capture itself. In a loud
// one the voices come apart first and the speaker is told from what is left of each: the other way round the
// television turns the person's own command into a stranger's, and it is dropped before anything could clean it.
//
// Nothing of a hearing is published until the turn it was for takes it (Report).
public sealed class CaptureListener(
    ISpeakerVerifier verifier,
    ITseExtractorClient extractor,
    VoiceSettings settings,
    TseAuditTrail audit,
    IMetricsPublisher metrics,
    ILogger<CaptureListener> logger)
{
    // How much of the silence after the speech is listened to. The gate's whole wait for more speech is mostly room:
    // without it voices in noise are told apart far better (5 dB over a television, 1.2 s commands pass 54 times in
    // 100 against 12), a capture scores the same at the pause it may end on as when it has, and there is less
    // to extract from.
    private static readonly TimeSpan _silenceKept = TimeSpan.FromMilliseconds(200);

    private static readonly byte[] _halfASecondOfNothing =
        WavCodec.Encode([new AudioChunk { Data = new byte[16_000], Format = AudioFormat.WyomingStandard }]);

    public bool ExtractsFrom(CaptureStats stats, SatelliteConfig config) =>
        settings.Tse.Mode != TseMode.Off && WhyNotExtracted(stats, config) is null;

    // A box short of memory swaps the extractor's model out between two commands hours apart, and reading it back
    // cost the first of them a second. So a wake heard in a loud room (as the satellite reports it, null where it
    // does not) has it extract from half a second of nothing. Nobody waits for it.
    public void WarmUp(SatelliteSession session, double? roomRms)
    {
        if (ExtractsFrom(new CaptureStats(0, roomRms ?? 0, 0, null), session.Config))
        {
            _ = extractor.ExtractAsync(_halfASecondOfNothing, $"{session.SatelliteId}:warm-up", CancellationToken.None);
        }
    }

    // Whether the capture is one to be let through whatever its voice.
    public bool Skips(CaptureStats stats, SatelliteConfig config) => verifier.Skips(stats.SpeechMs, config);

    // enforceMinSpeech is ISpeakerVerifier's. asker is whose questions to the extractor follow one another, each
    // ending the one before; the satellite's own unless told otherwise.
    public async Task<HeardCapture> HearAsync(
        SatelliteSession session, IReadOnlyList<AudioChunk> audio, CaptureStats stats, CancellationToken ct,
        bool enforceMinSpeech = true, string? asker = null)
    {
        var speech = ToTheEndOfItsSpeech(audio, stats);
        if (!ExtractsFrom(stats, session.Config))
        {
            return new HeardCapture(await asHeardAsync());
        }

        var recording = WavCodec.Encode(speech);
        var started = Stopwatch.GetTimestamp();
        var reply = await extractor.ExtractAsync(recording, asker ?? session.SatelliteId, ct);
        var run = new ExtractionRun((long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, recording);
        if (reply.Voices.Count == 0)
        {
            logger.LogWarning(
                "No voices were extracted for {Id} ({Failure}); the capture is taken as heard",
                session.SatelliteId, reply.Failure);
            return new HeardCapture(await asHeardAsync()) { Extraction = run with { Failure = reply.Failure } };
        }

        var speaker = await verifier.VerifyExtractedAsync(reply.Voices, stats.SpeechMs, session.Config, ct);
        var best = reply.Voices.FirstOrDefault(v => v.Speaker == speaker.BestMatch);
        return ForTurn(
            new HeardCapture(
                speaker,
                speaker.Decision == SpeakerDecision.Accepted && best is not null ? InFramesOf(speech, best.Audio) : null)
            {
                Extraction = run with { Best = best }
            },
            stats, session.Config, enforceMinSpeech);

        Task<SpeakerVerification> asHeardAsync() =>
            verifier.VerifyAsync(speech, stats.SpeechMs, session.Config, ct, enforceMinSpeech);
    }

    // What a hearing is worth to a turn that lets so little speech through unjudged, where it was made before anybody
    // knew which kind of turn it was for. A voice found in the noise is still its person's: only that they were not
    // found says nothing.
    public HeardCapture ForTurn(HeardCapture heard, CaptureStats stats, SatelliteConfig config, bool enforceMinSpeech) =>
        heard.Extracted is null && verifier.Skips(stats.SpeechMs, config, enforceMinSpeech)
            ? heard with { Speaker = new SpeakerVerification(SpeakerDecision.Skipped) }
            : heard;

    public void Report(SatelliteSession session, CaptureStats stats, HeardCapture heard)
    {
        if (settings.Tse.Mode == TseMode.Off)
        {
            return;
        }

        switch (heard.Extraction)
        {
            case null:
                publish(VoiceMetric.TseSkipped, outcome: WhyNotExtracted(stats, session.Config));
                break;
            case { Failure: { } failure } run:
                publish(VoiceMetric.TseFailed, failure, run.DurationMs);
                break;
            case var run:
                publish(VoiceMetric.TseInvoked, "ok");
                publish(VoiceMetric.TseLatencyMs, durationMs: run.DurationMs);
                if (run.Best is { } best)
                {
                    audit.Record(
                        heard.Speaker with { BestMatch = best.Speaker }, session.SatelliteId, stats.FloorRms,
                        run.DurationMs, run.Recording, WavCodec.Encode([best.Audio]));
                }
                break;
        }

        void publish(VoiceMetric metric, string? outcome = null, long? durationMs = null) =>
            metrics.Publish(new VoiceEvent
            {
                Metric = metric,
                Speaker = heard.Extraction?.Best?.Speaker,
                Outcome = outcome,
                DurationMs = durationMs,
                FloorRms = stats.FloorRms
            }.About(session));
    }

    private string? WhyNotExtracted(CaptureStats stats, SatelliteConfig config) =>
        !config.ResolveVerificationEnabled(settings.SpeakerVerification) ? "no_speaker"
        : settings.Tse.Mode == TseMode.Auto && stats.FloorRms < config.ResolveTseNoiseFloorThreshold(settings.Tse) ? "quiet"
        : null;

    private static IReadOnlyList<AudioChunk> ToTheEndOfItsSpeech(IReadOnlyList<AudioChunk> audio, CaptureStats stats)
    {
        var excess = TimeSpan.FromMilliseconds(stats.TrailingSilenceMs) - _silenceKept;
        var kept = audio.Count;
        while (kept > 0 && excess >= audio[kept - 1].Duration && excess > TimeSpan.Zero)
        {
            excess -= audio[--kept].Duration;
        }

        return kept == audio.Count ? audio : [.. audio.Take(kept)];
    }

    // A voice comes back as one run of audio, and SegmentedSpeechToText measures the room from frames: in a single
    // one the speech is its own noise floor, and nothing is written down.
    private static IReadOnlyList<AudioChunk> InFramesOf(IReadOnlyList<AudioChunk> capture, AudioChunk voice)
    {
        var frame = capture[0].Data.Length;
        return
        [
            .. Enumerable.Range(0, (voice.Data.Length + frame - 1) / frame).Select(i =>
                voice with { Data = voice.Data.Slice(i * frame, Math.Min(frame, voice.Data.Length - (i * frame))) })
        ];
    }
}
using Domain.DTOs.Voice;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Logging;

namespace McpChannelVoice.Services.Verification;

// Policy layer over the embedder + profiles: skip short captures, compare the capture's
// speech audio against enrolled household profiles, fail open on every error path. The
// backend factory (model load + profile build) runs lazily exactly once; a failure there
// pins the verifier to Unavailable rather than breaking voice.
public sealed class SpeakerVerifier : ISpeakerVerifier
{
    private readonly SpeakerVerificationSettings _settings;
    private readonly Lazy<(ISpeakerEmbedder Embedder, IReadOnlyList<SpeakerProfile> Profiles)?> _backend;

    public SpeakerVerifier(
        SpeakerVerificationSettings settings,
        Func<(ISpeakerEmbedder Embedder, IReadOnlyList<SpeakerProfile> Profiles)> backendFactory,
        ILogger<SpeakerVerifier> logger)
    {
        _settings = settings;
        _backend = new Lazy<(ISpeakerEmbedder, IReadOnlyList<SpeakerProfile>)?>(() =>
        {
            try
            {
                return backendFactory();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Speaker verification unavailable (fail-open)");
                return null;
            }
        });
        Logger = logger;
    }

    private ILogger<SpeakerVerifier> Logger { get; }

    public async Task<SpeakerVerification> VerifyAsync(
        IReadOnlyList<AudioChunk> captureAudio, long speechMs, SatelliteConfig config, CancellationToken ct,
        bool enforceMinSpeech = true) =>
        Skips(speechMs, config, enforceMinSpeech) ? new SpeakerVerification(SpeakerDecision.Skipped)
        : captureAudio.Count == 0 ? new SpeakerVerification(SpeakerDecision.Unavailable)
        : await JudgeAsync(
            async (embedder, profiles) =>
            {
                var pcm = Concat(captureAudio);
                var embedding = await Task.Run(() => embedder.Embed(pcm), ct);
                return [.. profiles.Select(p => new Match(p.Name, Similarity(embedding, p)))];
            },
            speechMs, config);

    public Task<SpeakerVerification> VerifyExtractedAsync(
        IReadOnlyList<ExtractedVoice> voices, long speechMs, SatelliteConfig config, CancellationToken ct) =>
        JudgeAsync(
            async (embedder, profiles) => await Task.WhenAll(voices.Join(
                profiles, v => v.Speaker, p => p.Name,
                (voice, profile) => Task.Run(
                    () => new Match(profile.Name, Similarity(embedder.Embed(voice.Audio.Data.Span), profile), voice.LevelDb), ct))),
            speechMs, config);

    private async Task<SpeakerVerification> JudgeAsync(
        Func<ISpeakerEmbedder, IReadOnlyList<SpeakerProfile>, Task<IReadOnlyList<Match>>> compare,
        long speechMs, SatelliteConfig config)
    {
        if (_backend.Value is not { Profiles.Count: > 0 } backend)
        {
            return new SpeakerVerification(SpeakerDecision.Unavailable);
        }

        try
        {
            var matches = await compare(backend.Embedder, backend.Profiles);
            var bar = EffectiveThreshold(speechMs, config);
            // Of those who pass, whoever leads the others; when none does, whoever came closest.
            var best = matches.Where(m => m.Similarity >= bar).OrderByDescending(m => m.Standing).FirstOrDefault()
                ?? matches.MaxBy(m => m.Similarity);
            return best is null ? new SpeakerVerification(SpeakerDecision.Unavailable)
                : best.Similarity < bar ? new SpeakerVerification(SpeakerDecision.Rejected, best.Similarity, best.Name)
                : new SpeakerVerification(
                    SpeakerDecision.Accepted, best.Similarity, best.Name, Identify(best, matches, bar, speechMs, config));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Speaker verification failed for this capture (fail-open)");
            return new SpeakerVerification(SpeakerDecision.Unavailable);
        }
    }

    private sealed record Match(string Name, double Similarity, double LevelDb = 0)
    {
        // With several voices each extracted for its own person, everybody of the household who was talking matches,
        // and similarity alone no longer says who was talking to the satellite: the louder was. In similarity a
        // decibel is worth this much (measured 2026-12-30 on 38 pairs, 3 s, one 10 dB over the other: the louder is
        // named 76 times in 100 against 63, the other 5 against 8).
        private const double PerDb = 0.03;

        public double Standing => Similarity + (PerDb * LevelDb);
    }

    private static double Similarity(float[] embedding, SpeakerProfile profile) =>
        profile.Prototypes.Max(e => OnnxSpeakerEmbedder.Cosine(embedding, e));

    public bool Skips(long speechMs, SatelliteConfig config, bool enforceMinSpeech = true) =>
        !config.ResolveVerificationEnabled(_settings)
        || (enforceMinSpeech && speechMs < _settings.MinVerifySpeechMs);

    // The less speech, the lower a person scores against their own profile, so the bar ramps linearly from the
    // short floor at MinVerifySpeechMs up to the full threshold at FullThresholdSpeechMs.
    private double EffectiveThreshold(long speechMs, SatelliteConfig config) =>
        Ramp(
            speechMs,
            config.ResolveShortSpeechSimilarityThreshold(_settings),
            config.ResolveSimilarityThreshold(_settings),
            config);

    private double EffectiveIdentifyThreshold(long speechMs, SatelliteConfig config) =>
        Ramp(
            speechMs,
            config.ResolveShortSpeechIdentifyThreshold(_settings),
            config.ResolveIdentifyThreshold(_settings),
            config);

    private double Ramp(long speechMs, double floor, double full, SatelliteConfig config)
    {
        var rampStart = _settings.MinVerifySpeechMs;
        var rampEnd = config.ResolveFullThresholdSpeechMs(_settings);
        if (speechMs >= rampEnd || rampEnd <= rampStart)
        {
            return full;
        }
        if (speechMs <= rampStart)
        {
            return floor;
        }
        return floor + ((full - floor) * (speechMs - rampStart) / (rampEnd - rampStart));
    }

    // Conclusive identity: name the accepted speaker only when the match clears the duration-ramped identify bar
    // and leads everybody else by IdentifyMargin. The doubtful band returns null, so the turn is the voice guest's
    // rather than a guessed person's. A voice that is itself no match leads nobody by being loud: a television is.
    private string? Identify(
        Match best, IReadOnlyList<Match> matches, double bar, long speechMs, SatelliteConfig config) =>
        best.Similarity >= EffectiveIdentifyThreshold(speechMs, config)
        && matches.Where(m => m != best).All(other =>
            (other.Similarity >= bar ? best.Standing - other.Standing : best.Similarity - other.Similarity)
            >= config.ResolveIdentifyMargin(_settings))
            ? best.Name
            : null;

    private static byte[] Concat(IReadOnlyList<AudioChunk> chunks)
    {
        var pcm = new byte[chunks.Sum(c => c.Data.Length)];
        var offset = 0;
        foreach (var chunk in chunks)
        {
            chunk.Data.Span.CopyTo(pcm.AsSpan(offset));
            offset += chunk.Data.Length;
        }
        return pcm;
    }
}
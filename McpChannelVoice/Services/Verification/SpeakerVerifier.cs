using Domain.DTOs.Voice;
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
        bool enforceMinSpeech = true)
    {
        if (Skips(speechMs, config, enforceMinSpeech))
        {
            return new SpeakerVerification(SpeakerDecision.Skipped);
        }

        var backend = _backend.Value;
        if (backend is null || backend.Value.Profiles.Count == 0 || captureAudio.Count == 0)
        {
            return new SpeakerVerification(SpeakerDecision.Unavailable);
        }

        try
        {
            var (embedder, profiles) = backend.Value;
            var pcm = Concat(captureAudio);
            var embedding = await Task.Run(() => embedder.Embed(pcm), ct);
            var ranked = profiles
                .Select(p => (p.Name, Similarity: p.Prototypes.Max(e => OnnxSpeakerEmbedder.Cosine(embedding, e))))
                .OrderByDescending(m => m.Similarity)
                .ToList();
            var best = ranked[0];
            var decision = best.Similarity >= EffectiveThreshold(speechMs, config)
                ? SpeakerDecision.Accepted
                : SpeakerDecision.Rejected;

            return new SpeakerVerification(
                decision, best.Similarity, best.Name, Identify(best, ranked, decision, speechMs, config));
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

    public bool Skips(long speechMs, SatelliteConfig config, bool enforceMinSpeech = true) =>
        !config.ResolveVerificationEnabled(_settings)
        || (enforceMinSpeech && speechMs < _settings.MinVerifySpeechMs);

    // Duration-aware accept bar: embeddings of short utterances are unreliable (genuine speech
    // collapses toward the impostor band under ~2s), so the bar ramps linearly from the short
    // floor at MinVerifySpeechMs up to the full threshold at FullThresholdSpeechMs.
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

    // Conclusive identity: name the speaker only when the match is Accepted, clears the
    // duration-ramped identify bar, and beats the runner-up by IdentifyMargin (auto-satisfied
    // with a single enrolled profile, which has no runner-up). The doubtful band returns null,
    // so the caller keeps the satellite's default identity rather than guess a person.
    private string? Identify(
        (string Name, double Similarity) best,
        IReadOnlyList<(string Name, double Similarity)> ranked,
        SpeakerDecision decision,
        long speechMs,
        SatelliteConfig config)
    {
        if (decision != SpeakerDecision.Accepted
            || best.Similarity < EffectiveIdentifyThreshold(speechMs, config))
        {
            return null;
        }
        var runnerUp = ranked.Count > 1 ? ranked[1].Similarity : double.NegativeInfinity;
        return best.Similarity - runnerUp >= config.ResolveIdentifyMargin(_settings) ? best.Name : null;
    }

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
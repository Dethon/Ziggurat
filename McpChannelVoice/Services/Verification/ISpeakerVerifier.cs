using Domain.DTOs.Voice;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services.Verification;

public enum SpeakerDecision
{
    Accepted,
    Rejected,
    Skipped,
    Unavailable
}

// IdentifiedSpeaker is the enrolled profile name to attribute this capture to — a person's account
// user id, which the dispatcher resolves to their account — set only when the match is *conclusive*:
// Accepted, past IdentifyThreshold, and clear of the runner-up by IdentifyMargin. Null (doubtful /
// skipped / unavailable / rejected) means the turn is the voice guest's. BestMatch is the raw
// top match regardless of the identify policy (telemetry); the two differ in the doubtful band.
public readonly record struct SpeakerVerification(
    SpeakerDecision Decision, double? Similarity = null, string? BestMatch = null,
    string? IdentifiedSpeaker = null);

public interface ISpeakerVerifier
{
    // captureAudio: the capture whole, but for the silence after its speech (CaptureListener); speechMs
    // the gate's speech total, which the short-utterance skip and the bars go by. enforceMinSpeech=false opts out of that skip for follow-up
    // terminal verification (a follow-up window holds the mic open beside a talking TV, so even
    // a short follow-up burst must be judged rather than passed through). The early-close check
    // keeps the skip: a capture still open at that mark is not necessarily someone speaking, and
    // judging silence as an unknown voice would reject on a foregone conclusion. Skipped (disabled
    // / too short) and Unavailable (no model, no profiles, inference failure) both mean "let the
    // capture through" — only Rejected blocks.
    Task<SpeakerVerification> VerifyAsync(
        IReadOnlyList<AudioChunk> captureAudio, long speechMs, SatelliteConfig config, CancellationToken ct,
        bool enforceMinSpeech = true);

    // Every enrolled voice alone, out of one capture (never none), each compared with its own person's profile
    // alone: extracted for somebody else, a voice is bent towards theirs. Never Skipped; however little speech
    // there was, what to make of it is the caller's.
    Task<SpeakerVerification> VerifyExtractedAsync(
        IReadOnlyList<ExtractedVoice> voices, long speechMs, SatelliteConfig config, CancellationToken ct);

    // Whether a capture with this much speech would be let through unjudged. Only when it would not may a
    // check made ahead, before anybody knew which kind of turn it was for, stand in for this one.
    bool Skips(long speechMs, SatelliteConfig config, bool enforceMinSpeech = true);
}
using Domain.DTOs.Voice;

namespace McpChannelVoice.Services.Tse;

// One enrolled person's voice, alone, out of a recording: as long as the recording, at one level however far away
// they were, and LevelDb how loud it was in there, against the recording whole.
public sealed record ExtractedVoice(string Speaker, AudioChunk Audio, double LevelDb);

// Every enrolled voice, or none and why: "rejected" where the sidecar is there and would not (nobody enrolled,
// the satellite has asked again), "unavailable" where it is not, "malformed" where its answer is no voices.
public sealed record TseExtractReply(IReadOnlyList<ExtractedVoice> Voices, string? Failure = null)
{
    public static TseExtractReply Failed(string why) => new([], why);
}

public interface ITseExtractorClient
{
    // satellite is who asks: the sidecar gives up an earlier question of its as it takes the next. Fail-open by
    // contract: only the caller's own cancellation surfaces as an exception.
    Task<TseExtractReply> ExtractAsync(byte[] recordingWav, string satellite, CancellationToken ct);
}
namespace Domain.DTOs.Voice;

public record SynthesisOptions
{
    public string? Voice { get; init; }
    public string? Language { get; init; }
    public AudioFormat? Format { get; init; }

    // Which channel the speech is for (VoiceChannels), for the count of what was used; none is a
    // satellite's.
    public string? Channel { get; init; }

    // The household the text is said for, where the voice is reached per household (a channel
    // asking a household's voice server); a voice that is one household's own ignores it.
    public string? TenantId { get; init; }
}
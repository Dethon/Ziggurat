namespace Domain.DTOs.Voice;

public record TranscriptionOptions
{
    public string? Language { get; init; }
    public string? ModelHint { get; init; }
    public TimeSpan? Timeout { get; init; }
    public string? Room { get; init; }
    public string? Locality { get; init; }

    // Per-satellite override of the configured whisper biasing prompt; null falls back to the
    // global Stt.OpenAi.Prompt inside the backend, symmetric with Language above.
    public string? PromptTemplate { get; init; }

    // Text that immediately precedes this audio — the prior segment's transcript when a
    // segmenting decorator split the utterance. Composed into whisper's initial prompt so a
    // fragment is decoded as the continuation it actually is.
    public string? PriorText { get; init; }
}
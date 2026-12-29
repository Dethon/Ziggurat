namespace Domain.Contracts;

// Whether a household has speech at all: whisper and Kokoro are its own voice server's, so one
// without a voice server connected has neither, and a channel says so instead of offering a
// microphone that cannot work.
public interface IHouseholdSpeech
{
    // Null where nobody could tell: no answer in time, or a refusal that is not about having none.
    Task<bool?> IsAvailableAsync(string? household, CancellationToken ct);
}
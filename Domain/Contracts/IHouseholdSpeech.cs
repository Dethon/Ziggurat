namespace Domain.Contracts;

// Whether a household has speech at all: whisper and Kokoro are its own voice server's, so one
// without a voice server connected has neither, and a channel says so instead of offering a
// microphone that cannot work.
public interface IHouseholdSpeech
{
    Task<bool> IsAvailableAsync(string? household, CancellationToken ct);
}
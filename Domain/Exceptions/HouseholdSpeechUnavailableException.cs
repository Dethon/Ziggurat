namespace Domain.Exceptions;

// The household has no speech to ask: it runs no voice server, the one it runs is not connected or
// does not serve speech yet, or the request was for no household at all. Distinct from a whisper or
// a Kokoro that was asked and failed, which is a recording or a run that did not work — this one is
// answered by saying speech is not there, and trying again changes nothing.
public sealed class HouseholdSpeechUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner)
{
    // What a person is told, on whichever channel they spoke.
    public const string ForPeople = "Speech needs your household's voice server, and it is not connected.";
}
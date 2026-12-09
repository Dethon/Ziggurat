namespace Infrastructure.Clients.Voice;

// Where a channel server asks for a household's speech: the relay's endpoint on the agent for the
// household's voice server, which every deployment has at the same place. A test or an eval names a
// voice server dialled directly, which is one household's and is presented no credential.
public record HouseholdSpeechSettings
{
    public string BaseUrl { get; init; } = "http://agent:8080/internal/relay/voice/";
}
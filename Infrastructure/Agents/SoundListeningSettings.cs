namespace Infrastructure.Agents;

// Who listens in place of a model that is not played a sound (SoundListener). No model named asks nobody,
// and such a turn is told that it cannot be played the sound.
public sealed record SoundListeningSettings
{
    // Asked through OpenRouter whatever answers the turn: a ChatGPT plan takes no sound.
    public string Model { get; init; } = "";

    // Room for ten minutes of quick talk.
    public int MaxOutputTokens { get; init; } = 8000;

    public double TimeoutSeconds { get; init; } = 120;
}
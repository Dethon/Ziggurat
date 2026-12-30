namespace McpChannelVoice.Settings;

public enum TseMode
{
    Off,
    Auto,
    Always
}

// Extraction of each enrolled voice from a loud room's captures (CaptureListener). Off never asks for it; Auto asks
// where what the room sounds like before the speech is at/above NoiseFloorThreshold; Always asks for every capture
// (diagnostic).
public record TseSettings
{
    public TseMode Mode { get; init; } = TseMode.Off;
    public string Endpoint { get; init; } = "http://tse-extractor:9098";
    // The turn waits for the answer: past this the capture is taken as it was heard.
    public int TimeoutMs { get; init; } = 10000;
    // RMS of 16-bit samples. A quiet office stays under it 96 turns in 100 (181 turns, 2026-12); a television 10 dB
    // under the voice is over it in 55, and over 120 in 67. A room's own is SatelliteConfig.Tse.
    public double NoiseFloorThreshold { get; init; } = 200;
    // Opt-in audio audit ring: null/empty disables. Each extraction writes
    // mixture.wav + extracted.wav + meta.json; oldest pruned beyond AuditMaxPairs.
    public string? AuditDir { get; init; }
    public int AuditMaxPairs { get; init; } = 50;
}
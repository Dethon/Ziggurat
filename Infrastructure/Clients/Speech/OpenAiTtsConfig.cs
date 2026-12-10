namespace Infrastructure.Clients.Speech;

public record OpenAiTtsConfig
{
    public string BaseUrl { get; init; } = "http://lemonade-speech:13305/v1";
    public string Model { get; init; } = "kokoro-v1";

    // Kokoro voice id. es-419 Spanish voices: ef_dora (female), em_alex, em_santa.
    // Castilian quality is deliberately out of scope for this migration.
    public string? Voice { get; init; } = "em_santa";

    // The voice for each language a text may be in, by ISO 639-1 code: a text surely in another
    // language than the voice asked for is said with that language's voice instead
    // (LanguageVoiceTextToSpeech). Telling languages apart takes two: with fewer there is nothing
    // to choose, and no language models are loaded.
    public IReadOnlyDictionary<string, string> Voices { get; init; } = new Dictionary<string, string>();
    public bool SwitchesVoices => Voices.Count > 1;

    // How sure the detector must be, 0 to 1, before a text counts as being in a language. High on
    // purpose: everything spoken passes through, and a Spanish sentence around an English title
    // ("Pongo The Dark Side of the Moon de Pink Floyd." reads 0.86 English) must stay Spanish. The
    // price is short English sentences left on the voice asked for.
    public double VoiceLanguageConfidence { get; init; } = 0.9;

    public double Speed { get; init; } = 1.2;

    // Per-sample int16 amplitude below which tail audio is treated as silence and trimmed from each
    // synthesized utterance, tightening the gap before the follow-up beep. 0 disables trimming.
    public int TrailingSilenceTrimThreshold { get; init; } = 500;
}
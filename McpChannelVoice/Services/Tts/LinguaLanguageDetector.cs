using Domain.Contracts;
using Lingua;

namespace McpChannelVoice.Services.Tts;

// Tells the language of a text from letter n-gram statistics, in process: well under a millisecond
// for a sentence, against the hundreds Kokoro takes to answer. The models are read here, at
// construction (about 0.8 s and 70 MB for two languages), so no reply waits for them. Only the
// languages the project file copies have models to read (LinguaModel in McpChannelVoice.csproj).
public sealed class LinguaLanguageDetector : ILanguageDetector
{
    private readonly LanguageDetector _detector;
    private readonly double _minConfidence;

    public LinguaLanguageDetector(IReadOnlyCollection<string> languages, double minConfidence)
    {
        _minConfidence = minConfidence;
        _detector = LanguageDetectorBuilder
            .FromLanguages([.. languages.Select(Known)])
            .WithPreloadedLanguageModels()
            .Build();

        // The first text told costs about 70 ms of one-off work the later ones do not; spent here
        // so the first reply does not pay it.
        Detect("Una frase cualquiera, a sentence like any other.");
    }

    public string? Detect(string text) =>
        _detector.ComputeLanguageConfidenceValues(text).MaxBy(c => c.Value) is { } best && best.Value >= _minConfidence
            ? best.Key.IsoCode6391().ToString().ToLowerInvariant()
            : null;

    private static Language Known(string code) =>
        Enum.TryParse<IsoCode6391>(code, ignoreCase: true, out var iso) && iso != IsoCode6391.None
            ? LanguageInfo.GetByIsoCode6391(iso)
            : throw new ArgumentException($"'{code}' is not a language whose text can be told (ISO 639-1).");
}
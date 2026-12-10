using Domain.Contracts;
using Domain.DTOs.Voice;

namespace Infrastructure.Clients.Speech;

// Says a text in the voice of the language it is written in. Kokoro detects nothing: it pronounces
// by the rules of the voice's language, which is the first letter of the voice's name, so English
// handed to a Spanish voice is read as if it were Spanish.
//
// The voice asked for is kept unless the text is surely in another language than that voice speaks
// and the configuration names a voice for it. So a satellite's own Spanish voice still says Spanish,
// an announcement that names an English voice still says English, and anything too short or too
// mixed to tell stays where it was. A caller that states the language (SynthesisOptions.Language)
// is believed over the letters. Each text is judged alone: nothing here remembers a conversation.
public sealed class LanguageVoiceTextToSpeech(
    ITextToSpeech inner, ILanguageDetector detector, OpenAiTtsConfig config) : ITextToSpeech
{
    // The languages Kokoro's voices come in, by the first letter of their names. A blend is
    // pronounced by its first voice. Any other name is one whose language is not ours to tell.
    private static readonly IReadOnlyDictionary<char, string> _languageByPrefix = new Dictionary<char, string>
    {
        ['a'] = "en",
        ['b'] = "en",
        ['e'] = "es",
        ['f'] = "fr",
        ['h'] = "hi",
        ['i'] = "it",
        ['j'] = "ja",
        ['p'] = "pt",
        ['z'] = "zh"
    };

    // No detector is a deployment with nothing to choose between (OpenAiTtsConfig.SwitchesVoices).
    public static ITextToSpeech Wrap(ITextToSpeech inner, ILanguageDetector? detector, OpenAiTtsConfig config) =>
        detector is null ? inner : new LanguageVoiceTextToSpeech(inner, detector, config);

    public IAsyncEnumerable<AudioChunk> SynthesizeAsync(string text, SynthesisOptions options, CancellationToken ct) =>
        inner.SynthesizeAsync(text, InTheTextsLanguage(text, options), ct);

    private SynthesisOptions InTheTextsLanguage(string text, SynthesisOptions options)
    {
        if (LanguageOf(options.Voice ?? config.Voice) is not { } spoken
            || (options.Language ?? detector.Detect(text)) is not { } written
            || written == spoken
            || !config.Voices.TryGetValue(written, out var voice))
        {
            return options;
        }

        return options with { Voice = voice, Language = written };
    }

    internal static string? LanguageOf(string? voice) =>
        voice is { Length: > 2 } && voice[2] == '_' && _languageByPrefix.TryGetValue(voice[0], out var language)
            ? language
            : null;
}
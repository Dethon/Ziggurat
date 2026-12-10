using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs.Voice;
using Infrastructure.Clients.Speech;
using Shouldly;

namespace Tests.Unit.Infrastructure.Clients.Speech;

public class LanguageVoiceTextToSpeechTests
{
    private static readonly OpenAiTtsConfig _config = new()
    {
        Voice = "em_santa",
        Voices = new Dictionary<string, string> { ["es"] = "em_santa", ["en"] = "am_michael" }
    };

    private sealed class RecordingTts : ITextToSpeech
    {
        public List<SynthesisOptions> Asked { get; } = [];

        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct)
        {
            Asked.Add(options);
            await Task.Yield();
            yield return new AudioChunk
            {
                Data = new byte[2],
                Format = new AudioFormat { SampleRateHz = 22050, SampleWidthBytes = 2, Channels = 1 }
            };
        }
    }

    private sealed class FixedDetector(string? language) : ILanguageDetector
    {
        public string? Detect(string text) => language;
    }

    private static async Task<SynthesisOptions> SpeakAsync(
        string? detected, SynthesisOptions options, OpenAiTtsConfig? config = null)
    {
        var inner = new RecordingTts();
        var sut = new LanguageVoiceTextToSpeech(inner, new FixedDetector(detected), config ?? _config);

        await foreach (var _ in sut.SynthesizeAsync("whatever", options, CancellationToken.None))
        {
        }

        return inner.Asked.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Synthesize_TextInAnotherLanguageThanTheVoice_IsSaidWithThatLanguagesVoice()
    {
        var asked = await SpeakAsync("en", new SynthesisOptions { Voice = "em_santa" });

        asked.Voice.ShouldBe("am_michael");
        asked.Language.ShouldBe("en");
    }

    // The household's channels name no voice: the configured one is what the text is measured against.
    [Fact]
    public async Task Synthesize_NoVoiceAsked_MeasuresTheConfiguredVoice()
    {
        var asked = await SpeakAsync("en", new SynthesisOptions { Channel = "webchat" });

        asked.Voice.ShouldBe("am_michael");
        asked.Channel.ShouldBe("webchat");
    }

    // A satellite with its own Spanish voice keeps it for Spanish, rather than being moved to the
    // voice the map names for Spanish.
    [Fact]
    public async Task Synthesize_TextInTheVoicesOwnLanguage_KeepsTheVoiceAsked()
    {
        var options = new SynthesisOptions { Voice = "ef_dora" };

        var asked = await SpeakAsync("es", options);

        asked.ShouldBeSameAs(options);
    }

    // An announcement that names a British voice is already in English.
    [Fact]
    public async Task Synthesize_BritishVoiceAndEnglishText_KeepsTheVoiceAsked()
    {
        var asked = await SpeakAsync("en", new SynthesisOptions { Voice = "bm_george" });

        asked.Voice.ShouldBe("bm_george");
    }

    [Fact]
    public async Task Synthesize_LanguageNotTold_KeepsTheVoiceAsked()
    {
        var options = new SynthesisOptions { Voice = "em_santa" };

        var asked = await SpeakAsync(null, options);

        asked.ShouldBeSameAs(options);
    }

    // Whoever wrote the text knows its language better than its letters show it.
    [Fact]
    public async Task Synthesize_LanguageStated_IsBelievedOverTheDetector()
    {
        var options = new SynthesisOptions { Voice = "em_santa", Language = "es" };

        var asked = await SpeakAsync("en", options);

        asked.ShouldBeSameAs(options);
    }

    [Fact]
    public async Task Synthesize_LanguageStatedIsNotTheVoices_IsSaidWithThatLanguagesVoice()
    {
        var asked = await SpeakAsync(null, new SynthesisOptions { Voice = "em_santa", Language = "en" });

        asked.Voice.ShouldBe("am_michael");
    }

    [Fact]
    public async Task Synthesize_NoVoiceForTheLanguage_KeepsTheVoiceAsked()
    {
        var asked = await SpeakAsync("fr", new SynthesisOptions { Voice = "em_santa" });

        asked.Voice.ShouldBe("em_santa");
    }

    // A voice whose language its name does not tell (an OpenAI alias) is left alone: there is
    // nothing to say the text is in another one.
    [Fact]
    public async Task Synthesize_VoiceOfNoKnownLanguage_KeepsTheVoiceAsked()
    {
        var asked = await SpeakAsync("en", new SynthesisOptions { Voice = "nova" });

        asked.Voice.ShouldBe("nova");
    }

    // A blend is pronounced in the language of its first voice.
    [Fact]
    public async Task Synthesize_BlendedVoice_IsMeasuredByItsFirstVoice()
    {
        var asked = await SpeakAsync("en", new SynthesisOptions { Voice = "ef_dora.5+af_heart.5" });

        asked.Voice.ShouldBe("am_michael");
    }

    [Fact]
    public void Wrap_NoDetector_AddsNothing()
    {
        var inner = new RecordingTts();

        LanguageVoiceTextToSpeech.Wrap(inner, null, _config).ShouldBeSameAs(inner);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void SwitchesVoices_TakesTwoLanguages(int languages, bool switches) =>
        new OpenAiTtsConfig
        {
            Voices = new[] { "es", "en" }.Take(languages).ToDictionary(l => l, _ => "em_santa")
        }.SwitchesVoices.ShouldBe(switches);
}
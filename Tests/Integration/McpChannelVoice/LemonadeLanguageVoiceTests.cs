using Domain.DTOs.Voice;
using Infrastructure.Clients.Speech;
using Infrastructure.Clients.Transcription;
using McpChannelVoice.Services.Stt;
using McpChannelVoice.Services.Tts;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;
using Xunit.Abstractions;

namespace Tests.Integration.McpChannelVoice;

// The shipped voices against the real Kokoro: an English sentence asked of the Spanish voice comes
// back said in English, which only whisper hearing English words in it can tell. It is also the one
// place a voice name the voices file does not hold is found out (Kokoro refuses it), since the unit
// suite never asks a real server. Skips where the Lemonade fixture does.
[Trait("Category", "External")]
[Collection(LemonadeCollection.Name)]
public class LemonadeLanguageVoiceTests(LemonadeFixture fixture, ITestOutputHelper output)
{
    private sealed class PassthroughFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }

    [SkippableFact]
    public async Task AnEnglishSentence_AskedOfTheSpanishVoice_IsSaidInEnglish()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var factory = new PassthroughFactory();
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(McpServerRegistrations.RepoRoot, "McpChannelVoice/appsettings.json"))
            .Build()
            .Get<VoiceSettings>()!.Tts.OpenAi with
        { BaseUrl = fixture.BaseUrl };
        var tts = new LanguageVoiceTextToSpeech(
            new OpenAiTextToSpeech(factory, shipped, TimeProvider.System, NullLogger<OpenAiTextToSpeech>.Instance),
            new LinguaLanguageDetector([.. shipped.Voices.Keys], shipped.VoiceLanguageConfidence),
            shipped);

        var chunks = await tts
            .SynthesizeAsync(
                "The weather tomorrow will be sunny, with a little wind in the afternoon.",
                new SynthesisOptions { Voice = shipped.Voices["es"] },
                cts.Token)
            .ToListAsync(cts.Token);

        var sttConfig = new OpenAiSttConfig
        {
            BaseUrl = fixture.BaseUrl,
            Language = "en",
            Model = LemonadeFixture.SttModel,
            RequestTimeout = TimeSpan.FromMinutes(10)
        };
        var stt = new OpenAiSpeechToText(
            new LemonadeTranscriptionClient(
                factory,
                sttConfig.ToTranscriptionClientConfig(),
                NullLogger<LemonadeTranscriptionClient>.Instance),
            sttConfig);
        var heard = await stt.TranscribeAsync(chunks.ToAsyncEnumerable(), new TranscriptionOptions(), cts.Token);

        output.WriteLine($"heard=\"{heard.Text}\"");
        heard.Text.ShouldContain("weather", Case.Insensitive);
        heard.Text.ShouldContain("afternoon", Case.Insensitive);
    }
}
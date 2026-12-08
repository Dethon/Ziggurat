using Domain.Contracts;
using Infrastructure.Clients.Transcription;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Speech;

// Becoming a speaking host is one call, as becoming a transcribing one is: the named Lemonade
// HttpClient and the Kokoro client behind ITextToSpeech, with each run's trailing silence trimmed.
// What is said is counted by the host, which is the one that knows whose household it was for.
public static class SpeechRegistration
{
    public static IServiceCollection AddLemonadeSpeech(this IServiceCollection services, OpenAiTtsConfig config)
    {
        services.AddHttpClient(LemonadeTranscriptionClient.ClientName);
        return services.AddSingleton<ITextToSpeech>(sp => SilenceTrimmingTextToSpeech.Wrap(
            new OpenAiTextToSpeech(
                sp.GetRequiredService<IHttpClientFactory>(),
                config,
                sp.GetRequiredService<ILogger<OpenAiTextToSpeech>>()),
            config.TrailingSilenceTrimThreshold));
    }
}
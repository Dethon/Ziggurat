using Domain.Contracts;
using Domain.DTOs.Tunnel;
using Infrastructure.Clients.Relay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Voice;

public static class HouseholdSpeechRegistration
{
    // A channel server's speech: one client behind the transcriber, the voice and the question of
    // whether a household has either, all answered by that household's voice server. caller and
    // credential are the server's own name (Mcp:Audience) and /mcp credential, which the relay asks
    // for; channel is what the household's count of speech is split by (VoiceChannels).
    public static IServiceCollection AddHouseholdSpeech(
        this IServiceCollection services, string voiceServerBaseUrl, string caller, string credential, string channel,
        TimeSpan transcriptionTimeout)
    {
        var voice = new Uri(voiceServerBaseUrl);
        var client = services.AddHttpClient(HouseholdSpeechClient.ClientName, client =>
        {
            client.BaseAddress = voice;
            // Each call bounds itself: a run of speech is read for as long as it is said.
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        if (RelayedCallProtocol.IsRelayed(voice))
        {
            client.AddHttpMessageHandler(() => new RelayedCallCredential(caller, credential));
        }

        return services
            .AddSingleton(sp => new HouseholdSpeechClient(
                sp.GetRequiredService<IHttpClientFactory>(), channel, transcriptionTimeout,
                sp.GetRequiredService<ILogger<HouseholdSpeechClient>>()))
            .AddSingleton<IAudioTranscriber>(sp => sp.GetRequiredService<HouseholdSpeechClient>())
            .AddSingleton<ITextToSpeech>(sp => sp.GetRequiredService<HouseholdSpeechClient>())
            .AddSingleton<IHouseholdSpeech>(sp => sp.GetRequiredService<HouseholdSpeechClient>());
    }
}
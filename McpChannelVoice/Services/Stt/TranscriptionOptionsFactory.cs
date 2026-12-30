using Domain.DTOs.Voice;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services.Stt;

public static class TranscriptionOptionsFactory
{
    public static TranscriptionOptions Create(SatelliteConfig config) =>
        new()
        {
            Language = config.Stt?.OpenAi?.Language,
            PromptTemplate = config.Stt?.OpenAi?.Prompt,
            Room = config.Room,
            Locality = config.Locality
        };
}
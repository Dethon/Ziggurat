using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services.Tse;

public sealed class TseExtractorClient(
    HttpClient http, TseSettings settings, ILogger<TseExtractorClient> logger) : ITseExtractorClient
{
    private sealed record Reply(IReadOnlyList<Voice>? Voices);
    private sealed record Voice(string Speaker, double LevelDb, byte[] Audio);

    public async Task<TseExtractReply> ExtractAsync(byte[] recordingWav, string satellite, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(settings.TimeoutMs);
            using var content = new ByteArrayContent(recordingWav);
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            var url = $"{settings.Endpoint.TrimEnd('/')}/extract?satellite={Uri.EscapeDataString(satellite)}";
            using var response = await http.PostAsync(url, content, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Voice extraction for {Satellite} returned {Status}", satellite, response.StatusCode);
                return TseExtractReply.Failed((int)response.StatusCode is >= 400 and < 500 ? "rejected" : "unavailable");
            }

            var reply = await response.Content.ReadFromJsonAsync<Reply>(cts.Token);
            return reply?.Voices is { Count: > 0 } voices
                ? new TseExtractReply([.. voices.Select(v => new ExtractedVoice(v.Speaker, WavCodec.Decode(v.Audio), v.LevelDb))])
                : TseExtractReply.Failed("malformed");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            logger.LogWarning(ex, "Voice extraction for {Satellite} answered with no voices", satellite);
            return TseExtractReply.Failed("malformed");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Voice extraction for {Satellite} failed", satellite);
            return TseExtractReply.Failed("unavailable");
        }
    }
}
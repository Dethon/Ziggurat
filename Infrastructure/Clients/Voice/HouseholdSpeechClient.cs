using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs.Tunnel;
using Domain.DTOs.Voice;
using Domain.Exceptions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Voice;

// A channel server's whisper and Kokoro: the ones of the household each request is for, asked of
// that household's own voice server through the relay (HouseholdSpeechProtocol). The deployment
// runs neither, so there is nothing to fall back to: a household whose voice server cannot be asked
// has no speech (HouseholdSpeechUnavailableException), and one whose whisper or Kokoro was asked
// and failed has a recording or a run that did not work (HttpRequestException).
//
// The model, the voice and the count of what was used are the voice server's: a model named on a
// request stays here, since the household's Lemonade holds the one it was started with and refuses
// any other.
public sealed class HouseholdSpeechClient(
    IHttpClientFactory factory,
    string channel,
    TimeSpan transcriptionTimeout,
    ILogger<HouseholdSpeechClient> logger) : IAudioTranscriber, ITextToSpeech, IHouseholdSpeech
{
    // Its own client, never the announce API's: that one gives up after seconds, and whisper takes
    // as long as the recording asks while a run of speech is read for as long as it is said.
    public const string ClientName = "household-speech";

    private const int BlockBytes = 8 * 1024;

    private static readonly TimeSpan _probeTimeout = TimeSpan.FromSeconds(5);

    private static readonly AudioFormat _format = new()
    {
        SampleRateHz = HouseholdSpeechProtocol.SampleRateHz, SampleWidthBytes = 2, Channels = 1
    };

    public async Task<bool?> IsAvailableAsync(string? household, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(household))
        {
            return false;
        }

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waiting.CancelAfter(_probeTimeout);
        try
        {
            using var request = Request(HttpMethod.Get, HouseholdSpeechProtocol.Path, household);
            using var response = await factory.CreateClient(ClientName).SendAsync(request, waiting.Token);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            if (IsNoSpeech(response.StatusCode))
            {
                return false;
            }

            logger.LogWarning(
                "Asked whether household {Household} has speech and was answered {Status}", household,
                (int)response.StatusCode);
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or SocketException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken ct)
    {
        var path = QueryHelpers.AddQueryString(
            HouseholdSpeechProtocol.TranscribePath,
            new Dictionary<string, string?>
            {
                [HouseholdSpeechProtocol.LanguageParameter] = request.Language,
                [HouseholdSpeechProtocol.FileNameParameter] = request.FileName
            }.Where(p => p.Value is not null));
        using var message = Request(HttpMethod.Post, path, Household(request.TenantId));
        message.Content = new ReadOnlyMemoryContent(request.Audio)
        {
            Headers = { ContentType = MediaTypeHeaderValue.Parse(request.MediaType) }
        };

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waiting.CancelAfter(request.Timeout ?? transcriptionTimeout);
        try
        {
            using var response = await SendAsync(message, HttpCompletionOption.ResponseContentRead, waiting.Token);
            return await response.Content.ReadFromJsonAsync<TranscriptionResult>(waiting.Token)
                   ?? throw new HttpRequestException("The household's voice server answered a reading with nothing.");
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("The household's whisper took too long to read a recording.", e);
        }
    }

    public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(
        string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        using var message = Request(HttpMethod.Post, HouseholdSpeechProtocol.SpeakPath, Household(options.TenantId));
        message.Headers.Add(HouseholdSpeechProtocol.ChannelHeader, options.Channel ?? channel);
        message.Content = JsonContent.Create(new HouseholdSpeech(text));

        using var response = await SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        await using var audio = await response.Content.ReadAsStreamAsync(ct);
        // A read ends wherever the network cut it, and a sample is two bytes: the odd one is kept
        // for the next block, so no chunk ever starts half-way through a sample.
        var buffer = new byte[BlockBytes];
        var kept = 0;
        while (await audio.ReadAsync(buffer.AsMemory(kept), ct) is var read and > 0)
        {
            var whole = (kept + read) & ~1;
            if (whole > 0)
            {
                yield return new AudioChunk { Data = buffer.AsSpan(0, whole).ToArray(), Format = _format };
            }

            kept = kept + read - whole;
            if (kept > 0)
            {
                buffer[0] = buffer[whole];
            }
        }
    }

    private static string Household(string? household) =>
        string.IsNullOrEmpty(household)
            ? throw new HouseholdSpeechUnavailableException("Speech is a household's, and this was for none.")
            : household;

    private static HttpRequestMessage Request(HttpMethod method, string path, string household)
    {
        // Relative to the client's base address, which ends where the voice server's own paths begin.
        var message = new HttpRequestMessage(method, path.TrimStart('/'));
        message.Headers.Add(RelayedCallProtocol.HouseholdHeader, household);
        return message;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage message, HttpCompletionOption completion, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await factory.CreateClient(ClientName).SendAsync(message, completion, ct);
        }
        catch (Exception e) when (e is HttpRequestException or SocketException)
        {
            throw new HouseholdSpeechUnavailableException(
                $"The household's voice server could not be reached: {e.Message}", e);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            var said = await response.Content.ReadAsStringAsync(ct);
            var reason = said.Length > 0 ? said : response.ReasonPhrase;
            throw IsNoSpeech(response.StatusCode)
                ? new HouseholdSpeechUnavailableException($"The household has no speech to ask: {reason}")
                : new HttpRequestException(
                    $"The household's voice server answered {(int)response.StatusCode}: {reason}", null,
                    response.StatusCode);
        }
    }

    // The relay's two ways of saying the voice server is not connected, its refusal of a household
    // it cannot reach one for, and a voice server from before it served speech. Anything else is a
    // server that is there and did not do it.
    private static bool IsNoSpeech(HttpStatusCode status) =>
        status is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound;
}
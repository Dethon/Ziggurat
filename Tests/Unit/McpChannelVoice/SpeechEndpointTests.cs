using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Domain.Contracts;
using Domain.DTOs.Voice;
using Mcp.Hosting.Tunnel;
using McpChannelVoice.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// A household's speech, for the deployment's channels: the chat hub and Telegram hand a recording or
// a run of text to the household's own voice server through the relay, and its whisper and Kokoro
// answer. Only the relay may ask.
public sealed class SpeechEndpointTests : IAsyncLifetime
{
    private const string Credential = "tunnel-credential";

    private readonly FakeTranscriber _transcriber = new();
    private readonly ScriptedSpeech _speech = new();
    private WebApplication _app = null!;

    public Task InitializeAsync() => StartAsync(tunnelled: true);

    private async Task StartAsync(bool tunnelled)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddSingleton<IAudioTranscriber>(_transcriber)
            .AddSingleton<ITextToSpeech>(_speech)
            .AddLogging();
        if (tunnelled)
        {
            builder.Services.AddSingleton(new RelayCredential(Credential));
        }

        _app = builder.Build();
        SpeechEndpoint.Map(_app);
        await _app.StartAsync();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task ARecording_IsReadByTheHouseholdsWhisper_AndComesBackWithItsDoubt()
    {
        _transcriber.Result = new()
        {
            Text = "enciende la luz", Language = "es", AvgLogProb = -0.2, NoSpeechProb = 0.1, AudioSeconds = 1.5
        };
        using var client = Relay();
        using var body = new ByteArrayContent([1, 2, 3, 4]);
        body.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");

        using var response = await client.PostAsync(
            $"{HouseholdSpeechProtocol.TranscribePath}?language=es&fileName=dictation-default.wav", body);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<TranscriptionResult>()).ShouldBe(_transcriber.Result);
        var request = _transcriber.Requests.ShouldHaveSingleItem();
        request.Audio.ToArray().ShouldBe([1, 2, 3, 4]);
        request.MediaType.ShouldBe("audio/wav");
        request.FileName.ShouldBe("dictation-default.wav");
        request.Language.ShouldBe("es");
        // The household's own model: Lemonade keeps one whisper warm and refuses another.
        request.Model.ShouldBeNull();
    }

    [Fact]
    public async Task Text_IsSaidByTheHouseholdsKokoro_AsPcmForTheChannelThatAsked()
    {
        _speech.Chunks = [[1, 0, 2, 0], [3, 0]];
        using var client = Relay();
        using var request = new HttpRequestMessage(HttpMethod.Post, HouseholdSpeechProtocol.SpeakPath)
        {
            Content = JsonContent.Create(new HouseholdSpeech("Hola."))
        };
        request.Headers.Add(HouseholdSpeechProtocol.ChannelHeader, "web");

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/octet-stream");
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe([1, 0, 2, 0, 3, 0]);
        _speech.Said.ShouldBe(["Hola."]);
        _speech.Options.Single().Channel.ShouldBe("web");
    }

    [Fact]
    public async Task AskingWhetherThereIsSpeech_IsAnswered()
    {
        using var client = Relay();

        (await client.GetAsync(HouseholdSpeechProtocol.Path)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    // The household's own Lemonade is down or refusing: said as that, never as the relay's "the
    // server cannot be reached", which a caller takes for a household with no speech at all.
    [Fact]
    public async Task AWhisperThatFails_IsAnsweredAsSpeechFailing()
    {
        _transcriber.Fails = new HttpRequestException("connection refused");
        using var client = Relay();

        using var response = await client.PostAsync(
            HouseholdSpeechProtocol.TranscribePath, new ByteArrayContent([1, 2]));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task AKokoroThatFailsBeforeAnyAudio_IsAnsweredAsSpeechFailing()
    {
        _speech.Fails = new HttpRequestException("connection refused");
        using var client = Relay();

        using var response = await client.PostAsJsonAsync(
            HouseholdSpeechProtocol.SpeakPath, new HouseholdSpeech("Hola."));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer somebody-else")]
    public async Task OnlyTheRelay_MayAsk(string? authorization)
    {
        using var client = _app.GetTestClient();
        if (authorization is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
        }

        (await client.GetAsync(HouseholdSpeechProtocol.Path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.PostAsync(HouseholdSpeechProtocol.TranscribePath, new ByteArrayContent([1])))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.PostAsJsonAsync(HouseholdSpeechProtocol.SpeakPath, new HouseholdSpeech("Hola.")))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _transcriber.Requests.ShouldBeEmpty();
        _speech.Said.ShouldBeEmpty();
    }

    // A voice server dialled directly has no relay, and so nobody who may ask.
    [Fact]
    public async Task AServerWithNoTunnel_AnswersNobody()
    {
        await _app.DisposeAsync();
        await StartAsync(tunnelled: false);
        using var client = Relay();

        (await client.GetAsync(HouseholdSpeechProtocol.Path)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private HttpClient Relay()
    {
        var client = _app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Credential);
        return client;
    }
}
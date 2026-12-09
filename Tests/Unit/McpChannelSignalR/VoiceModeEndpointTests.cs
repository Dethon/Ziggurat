using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;
using Domain.Exceptions;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Settings;
using McpChannelSignalR.VoiceMode;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

// Voice mode's two routes: a listen that ends when the hub's gate says the person stopped, and a
// run of text spoken back as PCM. Time here is the audio's own (the gate counts frames), so nothing
// waits.
public sealed class VoiceModeEndpointTests : IAsyncLifetime
{
    private const string Space = "default";
    private const int FrameSamples = 2048;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeTranscriber _transcriber = new();
    private readonly RecordingMetricsPublisher _metrics = new();
    private readonly ScriptedSpeech _speech = new();
    private readonly VoiceModeSettings _settings = new() { MaxSpeechChars = 60 };

    private AttachmentTickets _tickets = null!;
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        _tickets = new AttachmentTickets(new AttachmentSettings { TicketTtlSeconds = 60 }, _time);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddSingleton(_settings)
            .AddSingleton(new DictationSettings())
            .AddSingleton(_tickets)
            .AddSingleton<IAudioTranscriber>(_transcriber)
            .AddSingleton<ITextToSpeech>(_speech)
            .AddSingleton<IMetricsPublisher>(_metrics)
            .AddLogging();

        _app = builder.Build();
        _app.UseWebSockets();
        VoiceModeEndpoints.Map(_app);
        await _app.StartAsync();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task SpeechThenSilence_EndsTheListenAndComesBackAsWords()
    {
        _transcriber.Result = new() { Text = "  enciende la luz  " };
        using var socket = await ListenAsync(_tickets.MintDictation(Space).Token);

        var heard = await HeardAsync(socket, Utterance());

        heard.ShouldBe(
        [
            new VoiceModeHeard(VoiceModeHeard.SpeechEnded),
            new VoiceModeHeard(VoiceModeHeard.Transcript, "enciende la luz")
        ]);
    }

    // The whole capture goes to whisper as one recording, silence and all, in the container it reads.
    [Fact]
    public async Task WhatWasHeard_GoesToTheTranscriberAsOneWavForTheTicketsHousehold()
    {
        _transcriber.Result = new() { Text = "hola" };
        using var socket = await ListenAsync(_tickets.MintDictation(Space, "household-home").Token);

        await HeardAsync(socket, Utterance());

        var request = _transcriber.Requests.ShouldHaveSingleItem();
        request.TenantId.ShouldBe("household-home");
        request.MediaType.ShouldBe("audio/wav");
        Encoding.ASCII.GetString(request.Audio.Span[..4]).ShouldBe("RIFF");
        _metrics.Published.OfType<VoiceEvent>().ShouldContain(e =>
            e.Metric == VoiceMetric.UtteranceTranscribed && e.Channel == VoiceChannels.Web
            && e.Outcome == "spoken" && e.TenantId == "household-home");
    }

    [Fact]
    public async Task AWindowNobodySpeaksInto_EndsAsNoSpeechWithoutAskingWhisper()
    {
        using var socket = await ListenAsync(_tickets.MintDictation(Space).Token);

        var heard = await HeardAsync(socket, Silence(ms: _settings.Endpointing.WindowMs + 200));

        heard.ShouldBe([new VoiceModeHeard(VoiceModeHeard.NoSpeech)]);
        _transcriber.Requests.ShouldBeEmpty();
    }

    // Nobody reads these words before they are sent, so what whisper itself doubts is not a turn.
    [Theory]
    [InlineData("", null, null)]
    [InlineData("gracias", -1.6, null)]
    [InlineData("gracias", null, 0.9)]
    public async Task SoundThatIsNotWords_EndsAsNoSpeech(string text, double? avgLogProb, double? noSpeechProb)
    {
        _transcriber.Result = new() { Text = text, AvgLogProb = avgLogProb, NoSpeechProb = noSpeechProb };
        using var socket = await ListenAsync(_tickets.MintDictation(Space).Token);

        var heard = await HeardAsync(socket, Utterance());

        heard[^1].ShouldBe(new VoiceModeHeard(VoiceModeHeard.NoSpeech));
        _metrics.Published.OfType<VoiceEvent>().ShouldContain(e =>
            e.Metric == VoiceMetric.UtteranceTranscribed && e.Outcome == "dropped");
    }

    [Fact]
    public async Task ATranscriberFailure_IsSaidInWordsRatherThanThrown()
    {
        _transcriber.Fails = new TimeoutException("Lemonade did not answer");
        using var socket = await ListenAsync(_tickets.MintDictation(Space).Token);

        var heard = await HeardAsync(socket, Utterance());

        var last = heard[^1];
        last.Type.ShouldBe(VoiceModeHeard.Error);
        last.Text.ShouldNotBeNullOrWhiteSpace();
    }

    // The socket cuts frames where it likes; half a sample must never reach the gate as one.
    [Fact]
    public async Task FramesCutMidSample_AreHeardAsTheSameAudio()
    {
        _transcriber.Result = new() { Text = "hola" };
        using var socket = await ListenAsync(_tickets.MintDictation(Space).Token);

        var heard = await HeardAsync(socket, Utterance(), frameBytes: 1001);

        heard[^1].ShouldBe(new VoiceModeHeard(VoiceModeHeard.Transcript, "hola"));
        (_transcriber.Requests.Single().Audio.Length % 2).ShouldBe(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-ticket")]
    public async Task AListenWithoutALiveTicket_IsRefused(string? ticket)
    {
        var client = _app.GetTestServer().CreateWebSocketClient();

        var refused = await Should.ThrowAsync<InvalidOperationException>(
            () => client.ConnectAsync(ListenUri(ticket, Space), CancellationToken.None));

        refused.Message.ShouldContain("401");
    }

    [Fact]
    public async Task AListenWithATicketMintedInAnotherSpace_IsRefused()
    {
        var client = _app.GetTestServer().CreateWebSocketClient();

        await Should.ThrowAsync<InvalidOperationException>(
            () => client.ConnectAsync(ListenUri(_tickets.MintDictation("private").Token, Space), CancellationToken.None));
    }

    [Fact]
    public async Task ARunOfText_ComesBackAsTheSpeechClientsPcm()
    {
        _speech.Chunks = [[1, 2, 3, 4], [5, 6]];

        var response = await SpeakAsync(_tickets.MintDictation(Space, "household-home").Token, "Son las tres.");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe([1, 2, 3, 4, 5, 6]);
        _speech.Said.ShouldBe(["Son las tres."]);
        // Said by the household's own Kokoro, which is also the one that counts it.
        _speech.Options.ShouldHaveSingleItem().TenantId.ShouldBe("household-home");
        _metrics.Published.OfType<LemonadeUsageEvent>().ShouldBeEmpty();
    }

    // A household with no voice server connected has no Kokoro: said as that, apart from a run that
    // failed, so the page can say why instead of that something broke.
    [Fact]
    public async Task ARunOfTextForAHouseholdWithoutSpeech_IsAnsweredSayingSo()
    {
        _speech.Fails = new HouseholdSpeechUnavailableException("voice's tunnel is not open");

        var response = await SpeakAsync(_tickets.MintDictation(Space, "household-home").Token, "Hola.");

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).ShouldBe(HouseholdSpeechUnavailableException.ForPeople);
    }

    [Fact]
    public async Task AListenForAHouseholdWithoutSpeech_EndsSayingSo()
    {
        _transcriber.Fails = new HouseholdSpeechUnavailableException("voice's tunnel is not open");
        using var socket = await ListenAsync(_tickets.MintDictation(Space, "household-home").Token);

        var heard = await HeardAsync(socket, Utterance());

        heard[^1].ShouldBe(new VoiceModeHeard(VoiceModeHeard.Error, HouseholdSpeechUnavailableException.ForPeople));
    }

    [Fact]
    public async Task SpeakingWithoutALiveTicket_IsRefusedAndSaysNothing()
    {
        var response = await SpeakAsync(ticket: null, "Hola.");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        _speech.Said.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("Una frase mucho más larga de lo que una sola petición de voz puede llevar aquí.")]
    public async Task TextThatIsEmptyOrPastTheCap_IsRefusedAndSaysNothing(string text)
    {
        var response = await SpeakAsync(_tickets.MintDictation(Space).Token, text);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        _speech.Said.ShouldBeEmpty();
    }

    // Before any audio there is still a status line to say it on.
    [Fact]
    public async Task ASynthesisThatFailsBeforeAnyAudio_IsAnsweredInWordsAndCountsNothing()
    {
        _speech.Fails = new HttpRequestException("Kokoro is down");

        var response = await SpeakAsync(_tickets.MintDictation(Space).Token, "Hola.");

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await response.Content.ReadAsStringAsync()).ShouldNotBeNullOrWhiteSpace();
        _metrics.Published.OfType<LemonadeUsageEvent>().ShouldBeEmpty();
    }

    private Task<WebSocket> ListenAsync(string ticket) =>
        _app.GetTestServer().CreateWebSocketClient().ConnectAsync(ListenUri(ticket, Space), CancellationToken.None);

    private static Uri ListenUri(string? ticket, string space) => new(
        $"ws://localhost{VoiceModeEndpointPaths.Listen}?{VoiceModeEndpointPaths.SpaceQueryParameter}={space}"
        + (ticket is null ? "" : $"&{VoiceModeEndpointPaths.TicketQueryParameter}={ticket}"));

    private async Task<HttpResponseMessage> SpeakAsync(string? ticket, string text)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"{VoiceModeEndpointPaths.Speech}?{VoiceModeEndpointPaths.SpaceQueryParameter}={Space}")
        {
            Content = JsonContent.Create(new VoiceModeSpeech(text))
        };
        if (ticket is not null)
        {
            request.Headers.Add(VoiceModeEndpointPaths.TicketHeader, ticket);
        }

        return await _app.GetTestClient().SendAsync(request);
    }

    private byte[] Utterance() =>
        [.. Speech(ms: 800), .. Silence(ms: _settings.Endpointing.TrailingSilenceMs + 200)];

    // The page keeps sending frames until it is told to stop, and the hub stops reading once its
    // gate has decided: sent beside the read rather than before it, and let go once the hub has
    // closed, so a frame nobody will read holds nothing up.
    private static async Task<IReadOnlyList<VoiceModeHeard>> HeardAsync(
        WebSocket socket, byte[] pcm, int frameBytes = FrameSamples * 2)
    {
        using var sending = new CancellationTokenSource();
        var sent = SendAsync(socket, pcm, frameBytes, sending.Token);
        var heard = await ReadAllAsync(socket);
        await sending.CancelAsync();
        await sent;
        return heard;
    }

    private static async Task SendAsync(WebSocket socket, byte[] pcm, int frameBytes, CancellationToken ct)
    {
        try
        {
            foreach (var frame in pcm.Chunk(frameBytes))
            {
                await socket.SendAsync(frame, WebSocketMessageType.Binary, true, ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            // The hub closed, or the test is done listening.
        }
    }

    private static async Task<IReadOnlyList<VoiceModeHeard>> ReadAllAsync(WebSocket socket)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var heard = new List<VoiceModeHeard>();
        var buffer = new byte[4096];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, deadline.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return heard;
            }

            heard.Add(JsonSerializer.Deserialize<VoiceModeHeard>(
                buffer.AsSpan(0, result.Count), JsonSerializerOptions.Web)!);
        }
    }

    // A capture that opens on sound takes that sound for the room (AdaptiveLevelTracker), so speech
    // here starts the way it does in a room: after a moment of it.
    private static byte[] Speech(int ms) => [.. Silence(ms: 400), .. Tone(ms, amplitude: 8000)];

    private static byte[] Silence(int ms) => Tone(ms, amplitude: 40);

    private static byte[] Tone(int ms, int amplitude)
    {
        var samples = VoiceModeEndpointPaths.ListenSampleRateHz * ms / 1000;
        var pcm = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var value = (short)(amplitude * Math.Sin(2 * Math.PI * 220 * i / VoiceModeEndpointPaths.ListenSampleRateHz));
            pcm[i * 2] = (byte)(value & 0xFF);
            pcm[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }

        return pcm;
    }
}
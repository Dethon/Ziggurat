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

        await SendAsync(socket, Speech(ms: 800));
        await SendAsync(socket, Silence(ms: _settings.Endpointing.TrailingSilenceMs + 200));

        (await ReadAllAsync(socket)).ShouldBe(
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

        await SendAsync(socket, Speech(ms: 800));
        await SendAsync(socket, Silence(ms: _settings.Endpointing.TrailingSilenceMs + 200));
        await ReadAllAsync(socket);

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

        await SendAsync(socket, Silence(ms: _settings.Endpointing.WindowMs + 200));

        (await ReadAllAsync(socket)).ShouldBe([new VoiceModeHeard(VoiceModeHeard.NoSpeech)]);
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

        await SendAsync(socket, Speech(ms: 800));
        await SendAsync(socket, Silence(ms: _settings.Endpointing.TrailingSilenceMs + 200));

        (await ReadAllAsync(socket)).Last().ShouldBe(new VoiceModeHeard(VoiceModeHeard.NoSpeech));
        _metrics.Published.OfType<VoiceEvent>().ShouldContain(e =>
            e.Metric == VoiceMetric.UtteranceTranscribed && e.Outcome == "dropped");
    }

    [Fact]
    public async Task ATranscriberFailure_IsSaidInWordsRatherThanThrown()
    {
        _transcriber.Fails = new TimeoutException("Lemonade did not answer");
        using var socket = await ListenAsync(_tickets.MintDictation(Space).Token);

        await SendAsync(socket, Speech(ms: 800));
        await SendAsync(socket, Silence(ms: _settings.Endpointing.TrailingSilenceMs + 200));

        var last = (await ReadAllAsync(socket)).Last();
        last.Type.ShouldBe(VoiceModeHeard.Error);
        last.Text.ShouldNotBeNullOrWhiteSpace();
    }

    // The socket cuts frames where it likes; half a sample must never reach the gate as one.
    [Fact]
    public async Task FramesCutMidSample_AreHeardAsTheSameAudio()
    {
        _transcriber.Result = new() { Text = "hola" };
        using var socket = await ListenAsync(_tickets.MintDictation(Space).Token);
        var audio = Speech(ms: 800).Concat(Silence(ms: _settings.Endpointing.TrailingSilenceMs + 200)).ToArray();

        foreach (var frame in audio.Chunk(1001))
        {
            await socket.SendAsync(frame, WebSocketMessageType.Binary, true, CancellationToken.None);
        }

        (await ReadAllAsync(socket)).Last().ShouldBe(new VoiceModeHeard(VoiceModeHeard.Transcript, "hola"));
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
        _metrics.Published.OfType<LemonadeUsageEvent>().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            e => e.Use.ShouldBe(LemonadeUse.Speech),
            e => e.Amount.ShouldBe("Son las tres.".Length),
            e => e.Channel.ShouldBe(VoiceChannels.Web),
            e => e.TenantId.ShouldBe("household-home"));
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

    // A frame at a time, as the page's encoder sends them. The hub may close once its gate has
    // decided, so a send that finds the socket closing has nothing left to add.
    private static async Task SendAsync(WebSocket socket, byte[] pcm)
    {
        foreach (var frame in pcm.Chunk(FrameSamples * 2))
        {
            if (socket.State != WebSocketState.Open)
            {
                return;
            }

            try
            {
                await socket.SendAsync(frame, WebSocketMessageType.Binary, true, CancellationToken.None);
            }
            catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException)
            {
                return;
            }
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

    private sealed class ScriptedSpeech : ITextToSpeech
    {
        public IReadOnlyList<byte[]> Chunks { get; set; } = [[0, 0]];
        public Exception? Fails { get; set; }
        public List<string> Said { get; } = [];

        public async IAsyncEnumerable<AudioChunk> SynthesizeAsync(
            string text, SynthesisOptions options, [EnumeratorCancellation] CancellationToken ct)
        {
            Said.Add(text);
            await Task.Yield();
            if (Fails is not null)
            {
                throw Fails;
            }

            foreach (var chunk in Chunks)
            {
                yield return new AudioChunk
                {
                    Data = chunk,
                    Format = new AudioFormat
                    {
                        SampleRateHz = VoiceModeEndpointPaths.SpeechSampleRateHz,
                        SampleWidthBytes = 2,
                        Channels = 1
                    }
                };
            }
        }
    }
}
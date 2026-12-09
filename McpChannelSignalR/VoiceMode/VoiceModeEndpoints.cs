using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Domain.DTOs.Voice;
using Domain.DTOs.WebChat;
using Domain.Exceptions;
using Domain.Metrics;
using Infrastructure.Clients.Transcription;
using Infrastructure.Voice.Endpointing;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Settings;
using Microsoft.AspNetCore.Mvc;

namespace McpChannelSignalR.VoiceMode;

// The hub's half of WebChat's voice mode: hearing one utterance and saying one run of text. Both
// are stateless and keep nothing — the page drives the conversation and sends what it heard as an
// ordinary turn, so who is speaking and which conversation they are in stay the hub connection's
// to say. The ticket is dictation's: the same permission, to have this household's audio read.
public static class VoiceModeEndpoints
{
    private const string Channel = VoiceChannels.Web;

    private const string Refused = "That permission to listen was not accepted, so start voice mode again.";

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet(VoiceModeEndpointPaths.Listen, ListenAsync);
        app.MapPost(VoiceModeEndpointPaths.Speech, SpeakAsync).DisableAntiforgery();
    }

    private static async Task ListenAsync(
        HttpContext context,
        [FromQuery(Name = VoiceModeEndpointPaths.TicketQueryParameter)] string? ticket,
        [FromQuery(Name = VoiceModeEndpointPaths.SpaceQueryParameter)] string? space,
        AttachmentTickets tickets,
        VoiceModeSettings settings,
        DictationSettings dictation,
        IAudioTranscriber transcriber,
        IMetricsPublisher metrics,
        ILoggerFactory loggers)
    {
        if (tickets.ResolveDictation(ticket, space) is not { } scope)
        {
            await Results.Text(Refused, statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            await Results.BadRequest("Listening is a WebSocket.").ExecuteAsync(context);
            return;
        }

        var logger = loggers.CreateLogger(typeof(VoiceModeEndpoints));
        var ct = context.RequestAborted;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        try
        {
            var utterance = new Utterance(settings.Endpointing.CreateGate());
            var heard = await HearAsync(
                socket, utterance, TimeSpan.FromMilliseconds(settings.Endpointing.IdleTimeoutMs), ct);
            if (heard is null)
            {
                // The page hung up or went quiet: nobody is left to tell.
                return;
            }

            if (heard == SilenceGate.Decision.NoSpeech)
            {
                await SendAsync(socket, new VoiceModeHeard(VoiceModeHeard.NoSpeech), ct);
            }
            else
            {
                await SendAsync(socket, new VoiceModeHeard(VoiceModeHeard.SpeechEnded), ct);
                await SendAsync(
                    socket,
                    await ReadAsync(
                        utterance, scope, settings, dictation, transcriber, metrics.ForHousehold(scope.TenantId), logger, ct),
                    ct);
            }

            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
            // A page that left mid-listen is the ordinary end of one.
        }
    }

    // Frames until the gate decides. Null when the page closed or stopped sending first.
    private static async Task<SilenceGate.Decision?> HearAsync(
        WebSocket socket, Utterance utterance, TimeSpan idle, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waiting.CancelAfter(idle);
            ValueWebSocketReceiveResult frame;
            try
            {
                frame = await socket.ReceiveAsync(buffer.AsMemory(), waiting.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }

            if (frame.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            if (frame.MessageType != WebSocketMessageType.Binary)
            {
                continue;
            }

            if (utterance.Feed(buffer.AsSpan(0, frame.Count)) is var decision and not SilenceGate.Decision.Continue)
            {
                return decision;
            }
        }
    }

    private static async Task<VoiceModeHeard> ReadAsync(
        Utterance utterance,
        AttachmentTickets.DictationScope scope,
        VoiceModeSettings settings,
        DictationSettings dictation,
        IAudioTranscriber transcriber,
        IMetricsPublisher metrics,
        ILogger logger,
        CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            var result = await transcriber.TranscribeAsync(
                new TranscriptionRequest
                {
                    Audio = WavAudio.FromPcm(utterance.Pcm, Utterance.Format),
                    MediaType = WavAudio.MediaType,
                    FileName = $"voice-mode-{scope.SpaceSlug}.wav",
                    Language = dictation.Transcription.Language,
                    TenantId = scope.TenantId
                },
                ct);
            clock.Stop();

            var text = result.Text.Trim();
            // Null signals pass: a backend that stops reporting them must not drop every turn.
            var doubted = result.AvgLogProb < settings.AvgLogProbThreshold
                          || result.NoSpeechProb > settings.NoSpeechProbThreshold;
            var words = text.Length > 0 && !doubted;
            metrics.RecordTranscribed(Channel, words ? "spoken" : "dropped", result, clock.ElapsedMilliseconds);
            return words
                ? new VoiceModeHeard(VoiceModeHeard.Transcript, text)
                : new VoiceModeHeard(VoiceModeHeard.NoSpeech);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HouseholdSpeechUnavailableException e)
        {
            logger.LogInformation("Voice mode listened for a household with no speech: {Message}", e.Message);
            return new VoiceModeHeard(VoiceModeHeard.Error, HouseholdSpeechUnavailableException.ForPeople);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not read what voice mode heard: {Message}", e.Message);
            metrics.RecordFailure(Channel, e);
            return new VoiceModeHeard(VoiceModeHeard.Error, "I could not turn that into words.");
        }
    }

    private static Task SendAsync(WebSocket socket, VoiceModeHeard heard, CancellationToken ct) =>
        socket.SendAsync(
            JsonSerializer.SerializeToUtf8Bytes(heard, JsonSerializerOptions.Web),
            WebSocketMessageType.Text, endOfMessage: true, ct);

    private static async Task SpeakAsync(
        HttpContext context,
        [FromQuery(Name = VoiceModeEndpointPaths.SpaceQueryParameter)] string? space,
        [FromBody] VoiceModeSpeech speech,
        AttachmentTickets tickets,
        VoiceModeSettings settings,
        ITextToSpeech voice,
        ILoggerFactory loggers)
    {
        var ticket = context.Request.Headers[VoiceModeEndpointPaths.TicketHeader].FirstOrDefault();
        if (tickets.ResolveDictation(ticket, space) is not { } scope)
        {
            await Results.Text(Refused, statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
            return;
        }

        var text = speech.Text?.Trim() ?? "";
        if (text.Length == 0 || text.Length > settings.MaxSpeechChars)
        {
            await Results.BadRequest($"Send between 1 and {settings.MaxSpeechChars} characters to say.")
                .ExecuteAsync(context);
            return;
        }

        var ct = context.RequestAborted;
        var started = false;
        try
        {
            // Said, and counted, by the household's own Kokoro.
            var options = new SynthesisOptions { Channel = Channel, TenantId = scope.TenantId };
            await foreach (var chunk in voice.SynthesizeAsync(text, options, ct))
            {
                if (!started)
                {
                    started = true;
                    context.Response.ContentType = "application/octet-stream";
                }

                await context.Response.Body.WriteAsync(chunk.Data, ct);
                // Each block as it is made: the page plays the start of a run while its end is synthesized.
                await context.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The page stopped listening to it.
        }
        catch (HouseholdSpeechUnavailableException e)
        {
            // Thrown before any audio: there is nobody to have made some.
            loggers.CreateLogger(typeof(VoiceModeEndpoints))
                .LogInformation("Voice mode spoke for a household with no speech: {Message}", e.Message);
            await Results.Text(
                    HouseholdSpeechUnavailableException.ForPeople, statusCode: StatusCodes.Status503ServiceUnavailable)
                .ExecuteAsync(context);
        }
        catch (Exception e)
        {
            loggers.CreateLogger(typeof(VoiceModeEndpoints))
                .LogWarning(e, "Could not say a run of a reply: {Message}", e.Message);
            if (!started)
            {
                await Results.Text("I could not say that.", statusCode: StatusCodes.Status502BadGateway)
                    .ExecuteAsync(context);
                return;
            }

            // Mid-stream there is no status left to change: cut the body so the page hears a fault
            // rather than taking a truncated run for a whole one.
            context.Abort();
        }
    }
}
using Domain.Contracts;
using Domain.DTOs.Voice;
using Mcp.Hosting.Tunnel;

namespace McpChannelVoice.Services;

// The household's whisper and Kokoro for the deployment's channels (HouseholdSpeechProtocol). The
// same transcriber and voice the satellites use, so the model, its quality settings and the count
// of what was used are this server's and nobody passes them in.
//
// Only the relay may ask, presenting the credential this server's tunnel was opened with: there is
// no token for it, and a server with no tunnel answers nobody. Not behind the announce API's gate,
// which the household can switch off without meaning to lose its dictation.
public static class SpeechEndpoint
{
    // A dictation runs to two minutes of 16 kHz WAV, under 4 MB; a voice note is smaller still.
    private const long MaxRecordingBytes = 32 * 1024 * 1024;

    public static void Map(WebApplication app)
    {
        app.MapGet(HouseholdSpeechProtocol.Path, (HttpContext context) =>
            Refuse(context) ?? Results.NoContent());
        app.MapPost(HouseholdSpeechProtocol.TranscribePath, TranscribeAsync);
        app.MapPost(HouseholdSpeechProtocol.SpeakPath, SpeakAsync);
    }

    private static IResult? Refuse(HttpContext context) =>
        context.RequestServices.GetService<RelayCredential>()?.PresentedBy(context.Request) == true
            ? null
            : Results.Unauthorized();

    private static async Task<IResult> TranscribeAsync(
        HttpContext context, IAudioTranscriber transcriber, ILoggerFactory loggers, CancellationToken ct)
    {
        if (Refuse(context) is { } refused)
        {
            return refused;
        }

        if (context.Request.ContentLength > MaxRecordingBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        using var recording = new MemoryStream();
        await context.Request.Body.CopyToAsync(recording, ct);
        if (recording.Length > MaxRecordingBytes)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        try
        {
            return Results.Ok(await transcriber.TranscribeAsync(
                new TranscriptionRequest
                {
                    Audio = recording.ToArray(),
                    MediaType = context.Request.ContentType ?? "application/octet-stream",
                    FileName = Query(context, HouseholdSpeechProtocol.FileNameParameter),
                    Language = Query(context, HouseholdSpeechProtocol.LanguageParameter)
                },
                ct));
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Failed(loggers, e, "read a recording");
        }
    }

    private static async Task SpeakAsync(
        HouseholdSpeech speech, HttpContext context, ITextToSpeech voice, ILoggerFactory loggers, CancellationToken ct)
    {
        if (Refuse(context) is { } refused)
        {
            await refused.ExecuteAsync(context);
            return;
        }

        var options = new SynthesisOptions
        {
            Channel = context.Request.Headers[HouseholdSpeechProtocol.ChannelHeader].FirstOrDefault()
        };
        try
        {
            await foreach (var chunk in voice.SynthesizeAsync(speech.Text, options, ct))
            {
                // The status goes with the first audio: until then a failure can still be said.
                if (!context.Response.HasStarted)
                {
                    context.Response.ContentType = "application/octet-stream";
                }

                await context.Response.Body.WriteAsync(chunk.Data, ct);
                await context.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Whoever asked stopped listening.
        }
        catch (Exception e) when (!context.Response.HasStarted)
        {
            await Failed(loggers, e, "say a run of text").ExecuteAsync(context);
        }
        catch (Exception e)
        {
            // Half an answer cannot be taken back: cut, so the caller hears an end that is not one.
            loggers.CreateLogger(nameof(SpeechEndpoint)).LogWarning(e, "Speech failed part-way through a run of text");
            context.Abort();
        }
    }

    // 503 rather than a gateway's status: the relay answers those for a voice server it cannot
    // reach, and a caller takes them for a household with no speech at all.
    private static IResult Failed(ILoggerFactory loggers, Exception e, string doing)
    {
        loggers.CreateLogger(nameof(SpeechEndpoint)).LogWarning(e, "The household's Lemonade could not {Doing}", doing);
        return Results.Text(
            "The household's speech is not answering.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static string? Query(HttpContext context, string name) =>
        context.Request.Query[name].FirstOrDefault() is { Length: > 0 } value ? value : null;
}
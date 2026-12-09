using System.Text.Json;
using Domain.DTOs.Tunnel;
using Domain.DTOs.Voice;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Tests.E2E.Fixtures;

internal sealed partial class WebChatStack
{
    public string TranscriptFor(string space)
    {
        lock (_stub)
        {
            return _transcripts.TryGetValue(space, out var t) ? t : DefaultTranscript;
        }
    }

    public void SetTranscript(string space, string transcript)
    {
        lock (_stub)
        {
            _transcripts[space] = transcript;
        }
    }

    public int StatusFor(string space)
    {
        lock (_stub)
        {
            return _statuses.TryGetValue(space, out var s) ? s : 200;
        }
    }

    public void SetTranscriptionStatus(string space, int status)
    {
        lock (_stub)
        {
            _statuses[space] = status;
        }
    }

    public byte[]? LastAudioFor(string space)
    {
        lock (_stub)
        {
            return _lastAudio.TryGetValue(space, out var a) ? a : null;
        }
    }

    // Long enough that no gesture runs into it: a hold plus eight CDP moves passes four seconds under
    // load, and a short cap ended the discard case's recording mid-swipe. The case about the cap
    // shortens it for its own page.
    public TimeSpan RecordingCap { get; } = TimeSpan.FromMinutes(2);

    // A household's voice server as the hub asks it for speech (HouseholdSpeechProtocol), answered in
    // process and reached through the host gateway, so nothing about the browser's path to the
    // transcript is faked.
    private async Task<int> StartWhisperStubAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.ListenAnyIP(0));
        builder.Logging.ClearProviders();
        _whisper = builder.Build();

        // The stack's second household runs no voice server, from the start and for good: the hub
        // keeps what it was told for a while, so a household whose answer changed mid-run would be
        // read differently by whichever page asked first. Answered as the relay answers for a voice
        // server that is not connected.
        _whisper.Use(async (context, next) =>
        {
            if (ElsewhereHousehold.Length > 0
                && context.Request.Headers[RelayedCallProtocol.HouseholdHeader] == ElsewhereHousehold)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await context.Response.WriteAsync("voice is not connected");
                return;
            }

            await next(context);
        });

        _whisper.MapGet(HouseholdSpeechProtocol.Path, () => Results.NoContent());

        _whisper.MapPost(HouseholdSpeechProtocol.TranscribePath, async context =>
        {
            // dictation-<space>.wav, as the channel server names it.
            // voice-mode-<space>.wav is the same hub hearing a spoken turn.
            var space = Path.GetFileNameWithoutExtension(
                    context.Request.Query[HouseholdSpeechProtocol.FileNameParameter].ToString())
                .Replace("dictation-", "", StringComparison.Ordinal)
                .Replace("voice-mode-", "", StringComparison.Ordinal);
            // Kept, so a test can assert on the format the browser really encoded.
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer);
            lock (_stub)
            {
                _lastAudio[space] = buffer.ToArray();
            }

            var status = StatusFor(space);
            if (status != 200)
            {
                context.Response.StatusCode = status;
                await context.Response.WriteAsync("the transcriber is having a bad day");
                return;
            }

            await context.Response.WriteAsJsonAsync(
                new TranscriptionResult { Text = TranscriptFor(space), Language = "es" });
        });

        // A third of a second of tone in the raw PCM a voice server answers with, whatever the words.
        _whisper.MapPost(HouseholdSpeechProtocol.SpeakPath, async context =>
        {
            var tone = Enumerable.Range(0, HouseholdSpeechProtocol.SampleRateHz / 3)
                .SelectMany(i => BitConverter.GetBytes(
                    (short)(8_000 * Math.Sin(2 * Math.PI * 440 * i / (double)HouseholdSpeechProtocol.SampleRateHz))))
                .ToArray();
            context.Response.ContentType = "application/octet-stream";
            await context.Response.Body.WriteAsync(tone);
        });

        await _whisper.StartAsync();
        var address = _whisper.Urls.First();
        return new Uri(address).Port;
    }
}
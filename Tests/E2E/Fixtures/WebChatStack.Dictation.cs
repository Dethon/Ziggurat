using System.Text.Json;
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

    // whisper-server's own route, answered in process and reached through the host gateway, so nothing
    // about the browser's path to the transcript is faked.
    private async Task<int> StartWhisperStubAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.ListenAnyIP(0));
        builder.Logging.ClearProviders();
        _whisper = builder.Build();

        _whisper.MapPost("/v1/audio/transcriptions", async context =>
        {
            // Kept, so a test can assert on the format the browser really encoded.
            var form = await context.Request.ReadFormAsync();
            var space = "";
            if (form.Files.FirstOrDefault() is { } posted)
            {
                // dictation-<space>.wav, as the channel server names it.
                space = Path.GetFileNameWithoutExtension(posted.FileName ?? "")
                    .Replace("dictation-", "", StringComparison.Ordinal);
                using var buffer = new MemoryStream();
                await using var content = posted.OpenReadStream();
                await content.CopyToAsync(buffer);
                lock (_stub)
                {
                    _lastAudio[space] = buffer.ToArray();
                }
            }

            var status = StatusFor(space);
            if (status != 200)
            {
                context.Response.StatusCode = status;
                await context.Response.WriteAsync("the transcriber is having a bad day");
                return;
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                JsonSerializer.Serialize(new { text = TranscriptFor(space), language = "es" }));
        });

        await _whisper.StartAsync();
        var address = _whisper.Urls.First();
        return new Uri(address).Port;
    }
}
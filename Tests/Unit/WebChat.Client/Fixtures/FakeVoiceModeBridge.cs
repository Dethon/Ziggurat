using Microsoft.JSInterop;
using WebChat.Client.Contracts;
using WebChat.Client.State.Effects;

namespace Tests.Unit.WebChat.Client.Fixtures;

// The browser's microphone and speaker, as far as voice mode's loop is concerned. A test reads what
// the loop asked of them and plays the browser's part by calling the effect's callbacks.
public sealed class FakeVoiceModeBridge : IVoiceModeBridge
{
    private readonly List<string> _calls = [];

    // Null opens; anything else is why this browser cannot.
    public string? Unavailable { get; set; }

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    public IReadOnlyList<string> Said => [.. Calls.Where(c => c.StartsWith("say ")).Select(c => c.Split(' ', 4)[3])];

    public int Listens => Calls.Count(c => c.StartsWith("listen "));

    // The permission prompt, left unanswered until the test answers it.
    public TaskCompletionSource? Opening { get; set; }

    public async Task<string?> OpenAsync(DotNetObjectReference<VoiceModeEffect> callbacks)
    {
        _ = Record("open");
        if (Opening is { } opening)
        {
            await opening.Task;
        }

        return Unavailable;
    }

    public Task ListenAsync(string url, string cue) => Record($"listen {cue} {url}");

    public Task SayAsync(string url, string ticket, string text) => Record($"say {url} {ticket} {text}");

    public Task FinishSayingAsync() => Record("finish");

    public Task StopListeningAsync() => Record("stop-listening");

    public Task CloseAsync(bool done) => Record(done ? "close done" : "close");

    private Task Record(string call)
    {
        lock (_calls)
        {
            _calls.Add(call);
        }

        return Task.CompletedTask;
    }
}
using Microsoft.JSInterop;
using WebChat.Client.State.Effects;

namespace WebChat.Client.Contracts;

// The browser end of voice mode: the microphone, the encoder, the listen socket, the cues and the
// speaker all live in JavaScript, and no audio enters the WASM heap in either direction. It calls
// back only at decisions (VoiceModeEffect's JSInvokable methods).
public interface IVoiceModeBridge
{
    // Opens the microphone and the audio output, inside the gesture that asked for them. Null when
    // both opened; otherwise why this browser cannot, in words for the person.
    Task<string?> OpenAsync(DotNetObjectReference<VoiceModeEffect> callbacks);

    // Plays the cue, then streams the microphone to the hub until it says the utterance is over.
    Task ListenAsync(string url, string cue);

    // Queues one run of a reply behind the runs before it: fetched at once, played in order.
    Task SayAsync(string url, string ticket, string text);

    // No more runs are coming for this reply: the browser calls Said once the last has drained.
    Task FinishSayingAsync();

    // Hangs up a listen nobody needs the answer to any more; no callback follows it.
    Task StopListeningAsync();

    // Stops listening and speaking and lets the microphone go, with the done cue for a
    // conversation that ended rather than failed.
    Task CloseAsync(bool done);
}

public interface IVoiceModeService
{
    Task<HubResult<Domain.DTOs.WebChat.VoiceModeOptions>> GetOptionsAsync();
}
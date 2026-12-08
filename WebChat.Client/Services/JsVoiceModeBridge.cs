using Domain.DTOs.WebChat;
using Microsoft.JSInterop;
using WebChat.Client.Contracts;
using WebChat.Client.State.Effects;

namespace WebChat.Client.Services;

public sealed class JsVoiceModeBridge(IJSRuntime js) : IVoiceModeBridge
{
    public Task<string?> OpenAsync(DotNetObjectReference<VoiceModeEffect> callbacks) =>
        js.InvokeAsync<string?>("voiceMode.open", callbacks, VoiceModeEndpointPaths.SpeechSampleRateHz).AsTask();

    public Task ListenAsync(string url, string cue) => js.InvokeVoidAsync("voiceMode.listen", url, cue).AsTask();

    public Task SayAsync(string url, string ticket, string text) =>
        js.InvokeVoidAsync("voiceMode.say", url, VoiceModeEndpointPaths.TicketHeader, ticket, text).AsTask();

    public Task FinishSayingAsync() => js.InvokeVoidAsync("voiceMode.finishSaying").AsTask();

    public Task StopListeningAsync() => js.InvokeVoidAsync("voiceMode.stopListening").AsTask();

    public Task CloseAsync(bool done) => js.InvokeVoidAsync("voiceMode.close", done).AsTask();
}

public sealed class VoiceModeService(IChatLiveConnection liveConnection) : IVoiceModeService
{
    public Task<HubResult<VoiceModeOptions>> GetOptionsAsync() =>
        liveConnection.InvokeAsync<VoiceModeOptions>("GetVoiceModeOptions");
}
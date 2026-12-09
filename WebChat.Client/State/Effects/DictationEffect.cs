using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR;
using Microsoft.JSInterop;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// The .NET half of a dictation. The browser owns the microphone, the encoder, the gesture and the
// upload; this hands it the two things only the live connection can produce — the address to post
// to and the permission to post — and turns what it reports back into composer state.
//
// Everything here is a decision. The clock, the level meter and the travel of the discard hint are
// the browser's, written straight to the DOM, because a per-frame trip through the WASM heap would
// buy nothing and cost the frame.
public sealed class DictationEffect : IDisposable
{
    // How long a ticket asked for while the connection was coming back waits for it: the press's own
    // recording runs meanwhile, so most of it is time nobody waits on, and past it the person is told.
    public static readonly TimeSpan LiveAgainWithin = TimeSpan.FromSeconds(15);

    private readonly Dispatcher _dispatcher;
    private readonly ComposerStore _composerStore;
    private readonly SpaceStore _spaceStore;
    private readonly IDictationService _dictationService;
    private readonly IAttachmentService _attachmentService;
    private readonly AttachmentEndpointResolver _endpoints;
    private readonly IDictationBridge _bridge;
    private readonly ConnectionStore _connectionStore;
    private readonly TimeProvider _clock;
    private readonly ILogger<DictationEffect> _logger;

    private readonly IDisposable _stopRegistration;
    private readonly IDisposable _discardRegistration;
    private readonly IDisposable _topicRegistration;
    private readonly IDisposable _limitsRegistration;
    private readonly IDisposable _speechRegistration;
    private readonly IDisposable _liveAgainSubscription;

    private DotNetObjectReference<DictationEffect>? _self;

    public DictationEffect(
        Dispatcher dispatcher,
        ComposerStore composerStore,
        SpaceStore spaceStore,
        IDictationService dictationService,
        IAttachmentService attachmentService,
        AttachmentEndpointResolver endpoints,
        IDictationBridge bridge,
        ConnectionStore connectionStore,
        TimeProvider clock,
        ILogger<DictationEffect> logger)
    {
        _dispatcher = dispatcher;
        _composerStore = composerStore;
        _spaceStore = spaceStore;
        _dictationService = dictationService;
        _attachmentService = attachmentService;
        _endpoints = endpoints;
        _bridge = bridge;
        _connectionStore = connectionStore;
        _clock = clock;
        _logger = logger;

        _stopRegistration = dispatcher.RegisterHandler<StopDictation>(
            _ => _bridge.StopAsync().LogFaults(_logger, nameof(StopDictation)));
        _discardRegistration = dispatcher.RegisterHandler<DiscardDictation>(
            _ => _bridge.DiscardAsync().LogFaults(_logger, nameof(DiscardDictation)));

        // Words meant for one conversation must never surface in another, so leaving the topic
        // stops the microphone rather than letting the recording outlive the screen it started on.
        _topicRegistration = dispatcher.RegisterHandler<SelectTopic>(_ => DiscardIfRecording());

        // The limits need a live connection, so they can land after the first render registered
        // the microphone with the defaults. Changing the cap must never need a client deploy, and
        // that promise is only kept if the browser hears about it whenever it arrives.
        _limitsRegistration = dispatcher.RegisterHandler<AttachmentLimitsLoaded>(action =>
            _bridge.ConfigureAsync(
                    new DictationLimits(action.Limits.MaxDictationMs, action.Limits.MinDictationMs))
                .LogFaults(_logger, nameof(AttachmentLimitsLoaded)));

        _speechRegistration = dispatcher.RegisterHandler<LoadSpeechAvailability>(
            _ => LoadSpeechAvailabilityAsync().LogFaults(_logger, nameof(LoadSpeechAvailability)));
        _liveAgainSubscription = connectionStore.BecameLiveAgain.Subscribe(
            _ => LoadSpeechAvailabilityAsync().LogFaults(_logger, nameof(ConnectionStore.BecameLiveAgain)));
    }

    // Whether the household has speech at all, asked as the first load ends and whenever the page is
    // live again: a voice server started or stopped meanwhile is the microphone and the voice button
    // arriving or leaving. Not live, or a hub from before it answered this, it keeps what it had: the
    // controls stay, and a household with no speech is told why when it tries one.
    private async Task LoadSpeechAvailabilityAsync()
    {
        HubResult<bool> answered;
        try
        {
            answered = await _dictationService.HasSpeechAsync();
        }
        catch (HubException)
        {
            return;
        }

        if (answered.IsLive)
        {
            _dispatcher.Dispatch(new SpeechAvailabilityLoaded(answered.Value));
        }
    }

    // Whether the connection became live again since the epoch the failed call was made in, within
    // LiveAgainWithin.
    private async Task<bool> LiveAgainAsync(int epoch)
    {
        var live = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watching = _connectionStore.StateObservable
            .Subscribe(state =>
            {
                if (state.Status == ConnectionStatus.Connected && state.Epoch > epoch)
                {
                    live.TrySetResult();
                }
            });
        try
        {
            await live.Task.WaitAsync(LiveAgainWithin, _clock);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public async Task RegisterAsync(ElementReference microphone)
    {
        _self ??= DotNetObjectReference.Create(this);
        await _bridge.RegisterAsync(microphone, _self, await EnsureLimitsAsync());
    }

    // Minted per dictation, not per message: nothing is stored, so there is no slot to count and
    // no conversation to force into existence. The URL is resolved the same way the upload store's
    // is, because the transcription route lives beside it on the channel server.
    [JSInvokable]
    public async Task<DictationUpload?> MintTicketAsync()
    {
        try
        {
            var epoch = _connectionStore.State.Epoch;
            var ticket = await _dictationService.CreateTicketAsync();
            // A press that lands while the connection is coming back still records, so its words are
            // not lost to a reconnect over long before the person lets go: once live again, ask again.
            if (!ticket.IsLive && await LiveAgainAsync(epoch))
            {
                ticket = await _dictationService.CreateTicketAsync();
            }

            if (ticket is not { IsLive: true, Value: not null })
            {
                return null;
            }

            var url = await _endpoints.ResolveAsync(DictationEndpointPaths.Transcriptions);
            var space = Uri.EscapeDataString(_spaceStore.State.CurrentSlug);
            var limits = await EnsureLimitsAsync();
            return new DictationUpload(
                $"{url}?{DictationEndpointPaths.SpaceQueryParameter}={space}",
                ticket.Value.Token,
                limits.MaxMs,
                limits.MinMs);
        }
        catch (Exception exception)
        {
            // Rethrown rather than turned into a null: the browser puts the reason in front of
            // whoever is holding the phone, and this leaves the stack behind in the console for
            // whoever is reading it afterwards.
            _logger.LogWarning(exception, "Minting a dictation ticket failed");
            throw;
        }
    }

    [JSInvokable]
    public void Started() => _dispatcher.Dispatch(new DictationStarted());

    [JSInvokable]
    public void Latched() => _dispatcher.Dispatch(new DictationLatched());

    [JSInvokable]
    public void Ended() => _dispatcher.Dispatch(new DictationEnded());

    [JSInvokable]
    public void Discarded() => _dispatcher.Dispatch(new DictationDiscarded());

    [JSInvokable]
    public void Transcribed(string text) => _dispatcher.Dispatch(new DictationTranscribed(text));

    [JSInvokable]
    public void Failed(string reason) => _dispatcher.Dispatch(new DictationFailed(reason));

    [JSInvokable]
    public void Unavailable(string reason) => _dispatcher.Dispatch(new DictationUnavailable(reason));

    [JSInvokable]
    public void MisTapped(string hint) => _dispatcher.Dispatch(new DictationMisTapped(hint));

    public void Dispose()
    {
        _stopRegistration.Dispose();
        _discardRegistration.Dispose();
        _topicRegistration.Dispose();
        _limitsRegistration.Dispose();
        _speechRegistration.Dispose();
        _liveAgainSubscription.Dispose();
        _bridge.DisposeAsync().LogFaults(_logger, nameof(Dispose));
        _self?.Dispose();
    }

    private void DiscardIfRecording()
    {
        if (_composerStore.State.Dictation.IsRecording)
        {
            _dispatcher.Dispatch(new DiscardDictation());
        }
    }

    // The same call the composer already makes for the attachment rules, so the recording cap and
    // the mis-tap floor arrive with them and neither needs a client deploy to change.
    private async Task<DictationLimits> EnsureLimitsAsync()
    {
        var limits = _composerStore.State.Limits;
        if (limits is null)
        {
            var answered = await _attachmentService.GetLimitsAsync();
            if (answered is { IsLive: true, Value: not null })
            {
                _dispatcher.Dispatch(new AttachmentLimitsLoaded(answered.Value));
                limits = answered.Value;
            }
        }

        return limits is null
            ? new DictationLimits(
                AttachmentLimits.DefaultMaxDictationMs, AttachmentLimits.DefaultMinDictationMs)
            : new DictationLimits(limits.MaxDictationMs, limits.MinDictationMs);
    }
}
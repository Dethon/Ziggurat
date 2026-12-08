using Domain.DTOs.WebChat;
using Microsoft.JSInterop;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Services;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.VoiceMode;

namespace WebChat.Client.State.Effects;

// A satellite's turn-taking for the conversation on screen. The browser owns the microphone and the
// speaker; the hub decides when an utterance is over and makes the speech; this is the loop between
// them: listen, send what was heard as the person's own turn, say the reply in runs as it is
// written, and open the microphone again for a follow-up until nobody speaks into it.
//
// What was heard goes through the ordinary send (SendMessage, marked spoken), so the queue, the
// vouching and a new conversation's creation are the typed path's and not a second one.
//
// No barge-in, as on a satellite: the microphone is not streamed while the turn is thought about or
// said. The button, leaving the conversation and any failure end it at once.
public sealed class VoiceModeEffect : IDisposable
{
    public const string AwakeCue = "awake";
    public const string FollowUpCue = "follow-up";

    private readonly Dispatcher _dispatcher;
    private readonly VoiceModeStore _store;
    private readonly TopicsStore _topicsStore;
    private readonly SpaceStore _spaceStore;
    private readonly IDictationService _tickets;
    private readonly IVoiceModeService _voiceMode;
    private readonly AttachmentEndpointResolver _endpoints;
    private readonly IVoiceModeBridge _bridge;
    private readonly TimeProvider _clock;
    private readonly ILogger<VoiceModeEffect> _logger;
    private readonly IReadOnlyList<IDisposable> _registrations;

    private DotNetObjectReference<VoiceModeEffect>? _self;
    private VoiceModeOptions? _options;

    // The conversation this run of voice mode belongs to; null until its first turn starts one.
    private string? _topicId;
    private ReplyNarration? _narration;
    private bool _awaitingReply;
    private string? _toolsSeenFor;
    private string _lastContent = "";
    private string? _ticket;
    private int _followUps;

    // Moves whenever the loop ends or a turn begins, so a wait that outlived its turn does nothing.
    private int _turn;

    public VoiceModeEffect(
        Dispatcher dispatcher,
        VoiceModeStore store,
        TopicsStore topicsStore,
        SpaceStore spaceStore,
        IDictationService tickets,
        IVoiceModeService voiceMode,
        AttachmentEndpointResolver endpoints,
        IVoiceModeBridge bridge,
        TimeProvider clock,
        ILogger<VoiceModeEffect> logger)
    {
        _dispatcher = dispatcher;
        _store = store;
        _topicsStore = topicsStore;
        _spaceStore = spaceStore;
        _tickets = tickets;
        _voiceMode = voiceMode;
        _endpoints = endpoints;
        _bridge = bridge;
        _clock = clock;
        _logger = logger;

        _registrations =
        [
            dispatcher.RegisterHandler<ToggleVoiceMode>(_ =>
                (_store.State.IsOn ? EndAsync(done: true) : StartAsync()).LogFaults(_logger, nameof(ToggleVoiceMode))),
            dispatcher.RegisterHandler<StreamChunk>(OnChunk),
            dispatcher.RegisterHandler<StreamCompleted>(completed =>
                OnCompletedAsync(completed.TopicId).LogFaults(_logger, nameof(StreamCompleted))),
            dispatcher.RegisterHandler<SelectTopic>(OnTopicSelected)
        ];
    }

    private VoiceModePhase Phase => _store.State.Phase;

    private async Task StartAsync()
    {
        Show(VoiceModePhase.Starting);

        // Before anything that waits on the hub: the browser lets a page start audio only close
        // behind the press that asked for it.
        _self ??= DotNetObjectReference.Create(this);
        if (await _bridge.OpenAsync(_self) is { } unavailable)
        {
            _dispatcher.Dispatch(new ShowError(unavailable));
            Show(VoiceModePhase.Off);
            return;
        }

        var options = await _voiceMode.GetOptionsAsync();
        if (options is not { IsLive: true, Value: not null })
        {
            await FailAsync(NotLiveToast.Message);
            return;
        }

        // Turned off again while the microphone was being asked for.
        if (Phase != VoiceModePhase.Starting)
        {
            await _bridge.CloseAsync(done: false);
            return;
        }

        _options = options.Value;
        _topicId = _topicsStore.State.SelectedTopicId;
        _followUps = 0;
        await ListenAsync(AwakeCue);
    }

    private async Task ListenAsync(string cue)
    {
        var ticket = await _tickets.CreateTicketAsync();
        if (ticket is not { IsLive: true, Value: not null })
        {
            await FailAsync(NotLiveToast.Message);
            return;
        }

        // One permission for the turn: the listen, and every run of the reply said after it.
        _ticket = ticket.Value.Token;
        var listen = new UriBuilder(await EndpointAsync(VoiceModeEndpointPaths.Listen));
        listen.Scheme = listen.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs;
        var url = $"{listen.Uri}&{VoiceModeEndpointPaths.TicketQueryParameter}={Uri.EscapeDataString(_ticket)}";

        Show(VoiceModePhase.Listening);
        await _bridge.ListenAsync(url, cue);
    }

    private async Task<string> EndpointAsync(string path) =>
        $"{await _endpoints.ResolveAsync(path)}?{VoiceModeEndpointPaths.SpaceQueryParameter}="
        + Uri.EscapeDataString(_spaceStore.State.CurrentSlug);

    // The hub's gate ended the utterance; its words are being read.
    [JSInvokable]
    public void SpeechEnded()
    {
        if (Phase == VoiceModePhase.Listening)
        {
            Show(VoiceModePhase.Thinking);
        }
    }

    [JSInvokable]
    public void Heard(string text)
    {
        if (Phase is not (VoiceModePhase.Listening or VoiceModePhase.Thinking) || _awaitingReply || _options is null)
        {
            return;
        }

        Show(VoiceModePhase.Thinking);
        _narration = new ReplyNarration(_options.FirstSegmentMinChars, _options.SegmentMinChars);
        _toolsSeenFor = null;
        _lastContent = "";
        _awaitingReply = true;
        GiveUpUnansweredAsync(++_turn, _options.ReplyTimeoutMs).LogFaults(_logger, "voice reply timeout");

        // No attachments of its own, and none of the composer's: what is waiting there was put
        // there to be sent by hand.
        _dispatcher.Dispatch(new SendMessage(_topicId, text, [], Spoken: true));
    }

    // A window nobody spoke into: the conversation is over, as a satellite's is.
    [JSInvokable]
    public void HeardNothing() => EndAsync(done: true).LogFaults(_logger, nameof(HeardNothing));

    [JSInvokable]
    public void Failed(string reason) => FailAsync(reason).LogFaults(_logger, nameof(Failed));

    // The last run of the reply has drained from the speaker.
    [JSInvokable]
    public void Said() => FollowUpAsync().LogFaults(_logger, nameof(Said));

    private void OnChunk(StreamChunk chunk)
    {
        if (!_awaitingReply || chunk.TopicId != _topicId || _narration is null)
        {
            return;
        }

        _lastContent = chunk.Content ?? _lastContent;
        // Only as the tools begin: text written after them under the same message waits for its
        // sentence to end like any other.
        var messageId = chunk.MessageId ?? _toolsSeenFor;
        var toolsBegan = chunk.Tools is { Count: > 0 } && messageId != _toolsSeenFor;
        if (toolsBegan)
        {
            _toolsSeenFor = messageId;
        }

        Say(_narration.Heard(chunk.MessageId, _lastContent, toolsBegan));
    }

    private async Task OnCompletedAsync(string topicId)
    {
        if (!_awaitingReply || topicId != _topicId || _narration is null)
        {
            return;
        }

        _awaitingReply = false;
        Say(_narration.Ended());
        await _bridge.FinishSayingAsync();
    }

    private void Say(IReadOnlyList<string> runs)
    {
        if (runs.Count == 0 || _ticket is null)
        {
            return;
        }

        Show(VoiceModePhase.Speaking);
        SayAsync(runs, _ticket).LogFaults(_logger, nameof(Say));
    }

    private async Task SayAsync(IReadOnlyList<string> runs, string ticket)
    {
        var url = await EndpointAsync(VoiceModeEndpointPaths.Speech);
        foreach (var run in runs)
        {
            await _bridge.SayAsync(url, ticket, run);
        }
    }

    private async Task FollowUpAsync()
    {
        if (!_store.State.IsOn || _awaitingReply || _options is null)
        {
            return;
        }

        // A turn nothing was said to has no follow-up to wait for, and a conversation has a last one.
        if (_narration is not { SpokeAny: true } || ++_followUps > _options.MaxTurns)
        {
            await EndAsync(done: true);
            return;
        }

        // The echo tail: the room is still ringing with the reply.
        var turn = _turn;
        await Task.Delay(TimeSpan.FromMilliseconds(_options.PlaybackTailMs), _clock);
        if (turn == _turn && _store.State.IsOn)
        {
            await ListenAsync(FollowUpCue);
        }
    }

    private async Task GiveUpUnansweredAsync(int turn, int timeoutMs)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(timeoutMs), _clock);
        if (turn == _turn && _awaitingReply)
        {
            await EndAsync(done: true);
        }
    }

    private void OnTopicSelected(SelectTopic selected)
    {
        if (!_store.State.IsOn || selected.TopicId == _topicId)
        {
            return;
        }

        // The first turn of a conversation that did not exist yet: the send made it and opened it.
        if (_topicId is null && _awaitingReply && selected.TopicId is not null)
        {
            _topicId = selected.TopicId;
            return;
        }

        // Words meant for one conversation must never be heard into another.
        EndAsync(done: false).LogFaults(_logger, nameof(SelectTopic));
    }

    private async Task FailAsync(string reason)
    {
        _dispatcher.Dispatch(new ShowError(reason));
        await EndAsync(done: false);
    }

    private async Task EndAsync(bool done)
    {
        if (!_store.State.IsOn)
        {
            return;
        }

        _turn++;
        _awaitingReply = false;
        _narration = null;
        _ticket = null;
        _options = null;
        Show(VoiceModePhase.Off);
        await _bridge.CloseAsync(done);
    }

    private void Show(VoiceModePhase phase)
    {
        if (Phase != phase)
        {
            _dispatcher.Dispatch(new VoiceModeChanged(phase));
        }
    }

    public void Dispose()
    {
        _registrations.ToList().ForEach(registration => registration.Dispose());
        _self?.Dispose();
    }
}
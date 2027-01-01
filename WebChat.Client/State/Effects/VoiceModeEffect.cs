using System.Collections.Immutable;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Speech;
using Microsoft.JSInterop;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.VoiceMode;

namespace WebChat.Client.State.Effects;

// A satellite's turn-taking for the conversation on screen. The browser owns the microphone and the
// speaker; the hub decides when an utterance is over and makes the speech; this is the loop between
// them: listen, send what was heard as the person's own turn, say the reply in runs as it is
// written, and open the microphone again for a follow-up until nobody speaks into it.
//
// What was heard goes through the ordinary send (TurnSender), so the queue, the vouching and a new
// conversation's creation are the typed path's and not a second one, and what became of it is that
// send's answer: anything else that goes wrong on the page is not this conversation's to hear.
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
    private readonly StreamingStore _streamingStore;
    private readonly MessagesStore _messagesStore;
    private readonly UserIdentityStore _identity;
    private readonly IDictationService _tickets;
    private readonly IVoiceModeService _voiceMode;
    private readonly TurnSender _turns;
    private readonly ChannelEndpointResolver _endpoints;
    private readonly IVoiceModeBridge _bridge;
    private readonly ApprovalResponder _approvals;
    private readonly AskAcrossRenewal _hub;
    private readonly TimeProvider _clock;
    private readonly ILogger<VoiceModeEffect> _logger;
    private readonly IReadOnlyList<IDisposable> _registrations;

    private DotNetObjectReference<VoiceModeEffect>? _self;
    private VoiceModeOptions? _options;

    // The message whose reply is said, by its words until the stream has named it, the messages there were before the
    // first, and what of the replies was said. The narration is there from the words heard until the microphone opens
    // again.
    private string _asked = "";
    private string? _askedAs;
    private IReadOnlySet<string?> _before = new HashSet<string?>();
    private ReplyNarration? _narration;
    private bool _awaitingReply;

    // The messages the stream has told since then, and the person's whose turn it is telling: taken up after an
    // interruption it tells all of them again, and the turns before the awaited one are no news.
    private readonly HashSet<string> _told = [];
    private string? _telling;
    private string? _ticket;
    private string? _speechUrl;
    private bool _replyBegan;

    // The reply was over before this page could follow it, so it comes with the conversation, which is read next.
    private bool _overUnheard;

    // The reply was said to its end and the topic's stream goes on, with nobody known to be answered there.
    private bool _saidAndWaiting;
    private int _followUps;

    // The question this turn is stopped at, while it is being asked aloud, and how often it has been.
    private ToolApprovalRequestMessage? _approval;
    private int _approvalAsks;

    // The questions asked while that one is, oldest first: tool calls run side by side, and each waits for its answer.
    private ImmutableList<ToolApprovalRequestMessage> _approvalsNext = [];

    // A satellite's two tries (RequestApprovalTool): the question, and once more when not understood.
    private const int ApprovalAsks = 2;

    // Moves whenever the loop ends or a turn begins, so a wait that outlived its turn does nothing.
    private int _turn;

    public VoiceModeEffect(
        Dispatcher dispatcher,
        VoiceModeStore store,
        TopicsStore topicsStore,
        SpaceStore spaceStore,
        StreamingStore streamingStore,
        MessagesStore messagesStore,
        UserIdentityStore identity,
        OpenConversation openConversation,
        IDictationService tickets,
        IVoiceModeService voiceMode,
        TurnSender turns,
        ChannelEndpointResolver endpoints,
        IVoiceModeBridge bridge,
        ApprovalResponder approvals,
        AskAcrossRenewal hub,
        TimeProvider clock,
        ILogger<VoiceModeEffect> logger)
    {
        _dispatcher = dispatcher;
        _store = store;
        _topicsStore = topicsStore;
        _spaceStore = spaceStore;
        _streamingStore = streamingStore;
        _messagesStore = messagesStore;
        _identity = identity;
        _tickets = tickets;
        _voiceMode = voiceMode;
        _turns = turns;
        _endpoints = endpoints;
        _bridge = bridge;
        _approvals = approvals;
        _hub = hub;
        _clock = clock;
        _logger = logger;

        _registrations =
        [
            dispatcher.RegisterHandler<ToggleVoiceMode>(_ =>
                (_store.State.IsOn ? EndAsync(done: true) : StartAsync()).LogFaults(_logger, nameof(ToggleVoiceMode))),
            dispatcher.RegisterHandler<ReplyGrew>(OnReplyGrew),
            dispatcher.RegisterHandler<TurnAsked>(asked => OnTurnAskedAsync(asked).LogFaults(_logger, nameof(TurnAsked))),
            dispatcher.RegisterHandler<TurnEnded>(ended => OnTurnEndedAsync(ended).LogFaults(_logger, nameof(TurnEnded))),
            dispatcher.RegisterHandler<StreamCompleted>(completed =>
                OnCompletedAsync(completed.TopicId).LogFaults(_logger, nameof(StreamCompleted))),
            dispatcher.RegisterHandler<ReplySettled>(settled =>
                OnSettledAsync(settled.TopicId).LogFaults(_logger, nameof(ReplySettled))),

            // Words meant for one conversation must never be heard into another.
            openConversation.Left.Subscribe(_ =>
                EndAsync(done: false).LogFaults(_logger, nameof(OpenConversation))),
            dispatcher.RegisterHandler<ShowApproval>(OnApprovalAsked),

            // Settled on the card, by somebody else or by time: nobody is waiting on a spoken answer.
            dispatcher.RegisterHandler<ClearApproval>(cleared => OnApprovalGone(cleared.ApprovalId)),
            dispatcher.RegisterHandler<ApprovalResolved>(resolved => OnApprovalGone(resolved.ApprovalId)),
            dispatcher.RegisterHandler<TopicApprovalsReconciled>(OnApprovalsReconciled),

            // Its reply failed with nothing said of it: there is nothing left to wait for.
            dispatcher.RegisterHandler<ReplyFailed>(failed =>
            {
                if (Awaits(failed.TopicId) && !_replyBegan && !failed.AgentInitiated)
                {
                    EndAsync(done: false).LogFaults(_logger, nameof(ReplyFailed));
                }
            })
        ];
    }

    private VoiceModePhase Phase => _store.State.Phase;

    // The conversation talked in: the open one, since leaving it ends this. Null until its first turn starts it.
    private string? TopicId => _topicsStore.State.SelectedTopicId;

    private bool Streaming(string? topicId) =>
        topicId is not null && _streamingStore.State.StreamingTopics.Contains(topicId);

    private async Task StartAsync()
    {
        // A turn sent now would wait behind the reply being written, and that reply is not its answer.
        if (Streaming(TopicId))
        {
            _dispatcher.Dispatch(new ShowError("Voice mode can start once this reply is finished."));
            return;
        }

        Show(VoiceModePhase.Starting);
        var run = ++_turn;

        // Before anything that waits on the hub: the browser lets a page start audio only close
        // behind the press that asked for it.
        _self ??= DotNetObjectReference.Create(this);
        var unavailable = await _bridge.OpenAsync(_self);

        // Turned off while the microphone was being asked for, and perhaps on again: that is
        // another start's to finish, and the close already let this microphone go.
        if (run != _turn)
        {
            return;
        }

        if (unavailable is not null)
        {
            _dispatcher.Dispatch(new ShowError(unavailable));
            Show(VoiceModePhase.Off);
            return;
        }

        var options = await _hub.AskAsync(_voiceMode.GetOptionsAsync);
        if (run != _turn)
        {
            return;
        }

        if (options is not { IsLive: true, Value: not null })
        {
            await FailAsync(NotLiveToast.Message);
            return;
        }

        _options = options.Value;
        _followUps = 0;
        await ListenAsync(AwakeCue);
    }

    private async Task ListenAsync(string cue)
    {
        var turn = _turn;
        var ticket = await _hub.AskAsync(_tickets.CreateTicketAsync);
        var listenAt = await EndpointAsync(VoiceModeEndpointPaths.Listen);
        var speechAt = await EndpointAsync(VoiceModeEndpointPaths.Speech);
        if (turn != _turn)
        {
            return;
        }

        if (ticket is not { IsLive: true, Value: not null })
        {
            await FailAsync(NotLiveToast.Message);
            return;
        }

        // One permission for the turn: the listen, and every run of the reply said after it.
        // The address is settled here too: a run of the reply must reach the browser in the order
        // it was written, with nothing awaited between deciding to say it and asking for it.
        _ticket = ticket.Value.Token;
        _speechUrl = speechAt;
        var listen = new UriBuilder(listenAt);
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
        if (_approval is not null)
        {
            AnswerApprovalAsync(ApprovalGrammarParser.Parse(text)).LogFaults(_logger, nameof(AnswerApprovalAsync));
            return;
        }

        if (Phase is not (VoiceModePhase.Listening or VoiceModePhase.Thinking) || _awaitingReply || _options is null)
        {
            return;
        }

        Show(VoiceModePhase.Thinking);
        _narration = new ReplyNarration(_options.FirstSegmentMinChars, _options.SegmentMinChars);
        _asked = text;
        _askedAs = _telling = null;
        _told.Clear();
        _before = OnThePage().Select(message => message.MessageId).ToHashSet();
        _awaitingReply = true;
        _replyBegan = _overUnheard = _saidAndWaiting = false;

        // Behind a reply somebody else's turn started, this one waits in the queue and that reply is
        // not its answer: the words still go, as typed ones would, and the conversation is not spoken.
        if (Streaming(TopicId))
        {
            _turns.SendAsync(TopicId, text, []).LogFaults(_logger, nameof(Heard));
            EndAsync(done: true).LogFaults(_logger, nameof(Heard));
            return;
        }

        GiveUpUnansweredAsync(++_turn, _options.ReplyTimeoutMs).LogFaults(_logger, "voice reply timeout");
        SendAsync(_turn, text).LogFaults(_logger, nameof(Heard));
    }

    // No attachments of its own, and none of the composer's: what is waiting there was put
    // there to be sent by hand.
    private async Task SendAsync(int turn, string words)
    {
        var outcome = await _turns.SendAsync(TopicId, words, [], spoken: true);
        if (turn == _turn && outcome is not TurnOutcome.Started)
        {
            // Queued behind a reply this page had not heard start, as behind one it had (Heard). One that went
            // nowhere has said so itself, and no reply follows it.
            await EndAsync(done: outcome is TurnOutcome.Queued);
        }
    }

    // A window nobody spoke into: the conversation is over, as a satellite's is.
    [JSInvokable]
    public void HeardNothing() =>
        (_approval is null ? EndAsync(done: true) : AnswerApprovalAsync(ApprovalResponse.Ambiguous))
        .LogFaults(_logger, nameof(HeardNothing));

    [JSInvokable]
    public void Failed(string reason) => FailAsync(reason).LogFaults(_logger, nameof(Failed));

    // The last run of the reply has drained from the speaker.
    [JSInvokable]
    public void Said() =>
        (_approval is null ? FollowUpAsync() : HearApprovalAsync()).LogFaults(_logger, nameof(Said));

    // After the echo tail, as a follow-up is: the question ends on "sí o no", and the room still
    // ringing with it would be heard as the answer.
    private async Task HearApprovalAsync()
    {
        var turn = _turn;
        var asked = _approval;
        await Task.Delay(TimeSpan.FromMilliseconds(_options?.PlaybackTailMs ?? 0), _clock);
        if (turn == _turn && asked is not null && ReferenceEquals(asked, _approval))
        {
            await ListenAsync(FollowUpCue);
        }
    }

    // The turn has stopped at a question. It is asked the way a satellite asks it, in the words its
    // reader was measured against, and the card on screen stays the other way to answer.
    private void OnApprovalAsked(ShowApproval asked)
    {
        var id = asked.Request.ApprovalId;
        if (asked.TopicId is null || !Awaits(asked.TopicId) || asked.Request.IsSomebodyElses(Me)
            || _approval?.ApprovalId == id || _approvalsNext.Any(next => next.ApprovalId == id))
        {
            return;
        }

        _replyBegan = true;
        _approvalsNext = _approvalsNext.Add(asked.Request);
        AskNextApprovalAsync().LogFaults(_logger, nameof(OnApprovalAsked));
    }

    private async Task AskNextApprovalAsync()
    {
        if (_approval is not null || _approvalsNext.FirstOrDefault() is not { } next)
        {
            return;
        }

        _approvalsNext = _approvalsNext.RemoveAt(0);
        if (next.Requests.Any(request => request.Shows is not null))
        {
            // Read before it is agreed to, which is not done by ear: the card alone answers it.
            Say(["Léelo en la pantalla y contéstame ahí."]);
            await AskNextApprovalAsync();
            return;
        }

        _approval = next;
        _approvalAsks = 0;
        await AskApprovalAsync(again: false);
    }

    private async Task AskApprovalAsync(bool again)
    {
        if (_approval is not { } approval)
        {
            return;
        }

        _approvalAsks++;
        var tools = string.Join(", ", approval.Requests.Select(r => r.ToolName.Split("__").Last()));
        Say([$"{(again ? "No entendí. " : "")}¿Apruebas {tools}? Di sí o no."]);

        // The browser answers Said once the question has left the speaker, and the window opens.
        await _bridge.FinishSayingAsync();
    }

    // Only the word list reads the answer here: the satellites' judge bills the turn that asked,
    // which a page cannot name. What the list cannot read is asked once more and then left to the
    // card, so nothing is ever approved on a guess.
    private async Task AnswerApprovalAsync(ApprovalResponse answer)
    {
        if (_approval is not { } approval)
        {
            return;
        }

        if (answer == ApprovalResponse.Ambiguous && _approvalAsks < ApprovalAsks)
        {
            await AskApprovalAsync(again: true);
            return;
        }

        _approval = null;
        Show(VoiceModePhase.Thinking);
        if (answer != ApprovalResponse.Ambiguous)
        {
            await _approvals.RespondAsync(
                approval.ApprovalId,
                answer == ApprovalResponse.Approved ? ToolApprovalResult.Approved : ToolApprovalResult.Rejected);
        }

        await AskNextApprovalAsync();
    }

    // Settled while this page was away, which told it nothing.
    private void OnApprovalsReconciled(TopicApprovalsReconciled reconciled)
    {
        if (reconciled.TopicId == TopicId)
        {
            _approvalsNext.Prepend(_approval).OfType<ToolApprovalRequestMessage>()
                .Select(asked => asked.ApprovalId)
                .Except(reconciled.StillPending.Select(pending => pending.ApprovalId))
                .ToList()
                .ForEach(OnApprovalGone);
        }
    }

    private void OnApprovalGone(string approvalId)
    {
        _approvalsNext = _approvalsNext.RemoveAll(next => next.ApprovalId == approvalId);
        if (_approval?.ApprovalId != approvalId)
        {
            return;
        }

        _approval = null;
        if (Phase == VoiceModePhase.Listening)
        {
            Show(VoiceModePhase.Thinking);
            _bridge.StopListeningAsync().LogFaults(_logger, nameof(OnApprovalGone));
        }

        AskNextApprovalAsync().LogFaults(_logger, nameof(OnApprovalGone));
    }

    // The reply to what was heard is still to come or being written, as far as this page knows.
    private bool Awaits(string topicId) => _awaitingReply && !_overUnheard && topicId == TopicId;

    // What the stream tells now is of the awaited turn: no service's, beside it, nor one told again before it.
    private bool IsOfTheAwaited(string topicId, bool agentInitiated) =>
        Awaits(topicId) && !agentInitiated && _telling == _askedAs;

    private string? Me => _identity.State.SignedIn?.UserId;

    private void OnReplyGrew(ReplyGrew grew)
    {
        if (!IsOfTheAwaited(grew.TopicId, grew.AgentInitiated) || _narration is not { } narration)
        {
            return;
        }

        _replyBegan = true;
        Say(Heard(narration, grew.Message));
    }

    private static IReadOnlyList<string> Heard(ReplyNarration narration, ChatMessageModel message) =>
        narration.Heard(message.MessageId, message.Content, message.Tools is { Count: > 0 });

    // Whatever follows on the stream answers somebody else, or the person's own next message, which says so itself.
    private async Task OnTurnEndedAsync(TurnEnded ended)
    {
        if (IsOfTheAwaited(ended.TopicId, ended.AgentInitiated))
        {
            await SayWhatIsLeftAsync();
        }
    }

    // One's own typed meanwhile is part of one's own conversation, and its reply is said too. Any other person's says
    // that the reply awaited is over, where its end was told while the wire was lost. A service's turn runs beside.
    private async Task OnTurnAskedAsync(TurnAsked asked)
    {
        if (asked.TopicId != TopicId || _narration is null)
        {
            return;
        }

        _telling = asked.IsSentHere ? asked.Name : _telling;
        if (!_told.Add(asked.Name))
        {
            return;
        }

        if (asked.IsSentHere && asked.Message.SenderId == Me)
        {
            GoOnWith(asked.Name, asked.Message.Content);
        }
        else if (_saidAndWaiting)
        {
            await EndAsync(done: true);
        }
        else if (asked.IsSentHere && Awaits(asked.TopicId))
        {
            await ReplyOverAsync();
        }
    }

    private void GoOnWith(string name, string words)
    {
        _overUnheard = false;
        if (_awaitingReply && _askedAs is null && words == _asked)
        {
            _askedAs = name;
            return;
        }

        if (_awaitingReply)
        {
            Say(WhatIsLeft());
        }

        // A microphone about to open for a follow-up stays closed.
        _turn++;
        (_asked, _askedAs) = (words, name);
        _awaitingReply = _replyBegan = true;
        _saidAndWaiting = false;
    }

    private async Task OnCompletedAsync(string topicId)
    {
        if (topicId != TopicId)
        {
            return;
        }

        if (_awaitingReply)
        {
            await ReplyOverAsync();
        }
        else if (_saidAndWaiting)
        {
            await FollowUpAsync();
        }
    }

    // Its end was not told: none of it seen, it may be on the page only once the conversation is read again.
    private async Task ReplyOverAsync()
    {
        if (!_replyBegan && !ReplyOnThePage().Any())
        {
            _overUnheard = true;
            return;
        }

        await SayWhatIsLeftAsync();
    }

    // Read now, the reply is on the page or there was none to say.
    private async Task OnSettledAsync(string topicId)
    {
        if (_awaitingReply && _overUnheard && !_replyBegan && topicId == TopicId && !Streaming(topicId))
        {
            await SayWhatIsLeftAsync();
        }
    }

    private async Task SayWhatIsLeftAsync()
    {
        _awaitingReply = false;

        // A question the turn ended under (refused elsewhere, timed out) has no answer to wait for.
        _approvalsNext = [];
        if (_approval is { } unanswered)
        {
            OnApprovalGone(unanswered.ApprovalId);
        }

        Say(WhatIsLeft());
        await _bridge.FinishSayingAsync();
    }

    private IReadOnlyList<string> WhatIsLeft() => _narration is { } narration
        ? [.. ReplyOnThePage().SelectMany(message => Heard(narration, message)), .. narration.Ended()]
        : [];

    // The reply as the page shows it once it is over. One that ended while its wire was lost has an end nothing
    // told as it was written: the page read it with the conversation. A message without an id cannot be told
    // from one already said, and one from before the words were heard answered the same words said earlier.
    private IEnumerable<ChatMessageModel> ReplyOnThePage()
    {
        var page = OnThePage();
        var asked = page.ToList().FindLastIndex(m => m.Role == "user"
            && (_askedAs is null || m.CorrelationId is null ? m.Content == _asked : m.CorrelationId == _askedAs));
        return asked < 0
            ? []
            : page.Skip(asked + 1).TakeWhile(m => m.Role != "user")
                .Where(m => m is { MessageId: not null, IsError: false } && !_before.Contains(m.MessageId));
    }

    private IReadOnlyList<ChatMessageModel> OnThePage() =>
        TopicId is { } topicId ? _messagesStore.State.For(topicId).Messages : [];

    private void Say(IReadOnlyList<string> runs)
    {
        if (runs.Count == 0 || _ticket is not { } ticket || _speechUrl is not { } url)
        {
            return;
        }

        Show(VoiceModePhase.Speaking);
        runs.ToList().ForEach(run => _bridge.SayAsync(url, ticket, run).LogFaults(_logger, nameof(Say)));
    }

    private async Task FollowUpAsync()
    {
        if (!_store.State.IsOn || _awaitingReply || _options is null)
        {
            return;
        }

        // The stream's end comes after the reply's, and the queue's next message later still.
        _saidAndWaiting = TopicId is { } topicId && Streaming(topicId) && !_streamingStore.State.TurnsOn(topicId).Any;
        if (_saidAndWaiting)
        {
            Show(VoiceModePhase.Thinking);
            return;
        }

        // A turn nothing was said to has no follow-up to wait for, a conversation has a last one, and words heard
        // while somebody else is being answered would wait behind that (StartAsync).
        if (_narration is not { SpokeAny: true } || Streaming(TopicId) || ++_followUps > _options.MaxTurns)
        {
            await EndAsync(done: true);
            return;
        }

        // The echo tail: the room is still ringing with the reply.
        var turn = _turn;
        await Task.Delay(TimeSpan.FromMilliseconds(_options.PlaybackTailMs), _clock);
        if (turn == _turn && _store.State.IsOn)
        {
            _narration = null;
            await ListenAsync(FollowUpCue);
        }
    }

    private async Task GiveUpUnansweredAsync(int turn, int timeoutMs)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(timeoutMs), _clock);
        if (turn == _turn && _awaitingReply && !_replyBegan)
        {
            await EndAsync(done: true);
        }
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
        _awaitingReply = _saidAndWaiting = false;
        _narration = null;
        _ticket = null;
        _approval = null;
        _approvalsNext = [];
        _speechUrl = null;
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
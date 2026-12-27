using Domain.DTOs.Channel;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Helpers;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// A person rewriting a conversation from its page, and every page told it was rewritten. What the page
// shows afterwards is always the history read again, never the page's own guess at what changed: the
// line, the versions and the ids are the store's.
public sealed class HistoryEditEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly TopicStreams _topicStreams;
    private readonly ITopicService _topicService;
    private readonly ILogger<HistoryEditEffect> _logger;
    private readonly IDisposable[] _registrations;

    // The echoes still to come of rewrites this page made, by topic: the hub tells the topic's whole
    // audience, this page included, and this page shows the result already — and may be sending the
    // edited words by the time its echo lands.
    private readonly Dictionary<string, int> _ownEchoes = [];

    // The topics told rewritten before this page had read them: a second page opening on a conversation
    // is told of a rewrite while its first read is still on its way, and that read may hold the line as
    // it was before. Each is read again as soon as it is in.
    private readonly HashSet<string> _changedBeforeRead = [];

    public HistoryEditEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        MessagesStore messagesStore,
        TopicStreams topicStreams,
        ITopicService topicService,
        ILogger<HistoryEditEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _messagesStore = messagesStore;
        _topicStreams = topicStreams;
        _topicService = topicService;
        _logger = logger;
        _registrations =
        [
            dispatcher.RegisterHandler<DeleteMessagesFrom>(a =>
                HandleDeleteFromAsync(a.TopicId, a.EntryId).LogFaults(_logger, nameof(DeleteMessagesFrom))),
            dispatcher.RegisterHandler<EditAndRerun>(a =>
                HandleEditAndRerunAsync(a.TopicId, a.EntryId, a.Text).LogFaults(_logger, nameof(EditAndRerun))),
            dispatcher.RegisterHandler<EditMessageInPlace>(a =>
                HandleEditInPlaceAsync(a.TopicId, a.EntryId, a.Text).LogFaults(_logger, nameof(EditMessageInPlace))),
            dispatcher.RegisterHandler<RerollLastReply>(a =>
                HandleRerollAsync(a.TopicId, a.ConfigPatch).LogFaults(_logger, nameof(RerollLastReply))),
            dispatcher.RegisterHandler<ContinueFromCall>(a =>
                HandleContinueFromCallAsync(a.TopicId, a.EntryId, a.CallId).LogFaults(_logger, nameof(ContinueFromCall))),
            dispatcher.RegisterHandler<ForkFrom>(a =>
                HandleForkAsync(a.TopicId, a.EntryId).LogFaults(_logger, nameof(ForkFrom))),
            dispatcher.RegisterHandler<SwitchMessageVersion>(a =>
                HandleSwitchVersionAsync(a.TopicId, a.Slot, a.Index).LogFaults(_logger, nameof(SwitchMessageVersion))),
            dispatcher.RegisterHandler<HistoryChanged>(a =>
                HandleHistoryChangedAsync(a.TopicId).LogFaults(_logger, nameof(HistoryChanged))),
            dispatcher.RegisterHandler<MessagesLoaded>(a =>
                ReadAgainIfChangedBeforeAsync(a.TopicId).LogFaults(_logger, nameof(MessagesLoaded))),
            dispatcher.RegisterHandler<ReplyResumed>(a =>
                ReadAgainIfChangedBeforeAsync(a.TopicId).LogFaults(_logger, nameof(ReplyResumed)))
        ];
    }

    public Task<bool> HandleDeleteFromAsync(string topicId, string entryId) =>
        RewriteAsync(topicId, (topic, lastSeen) =>
            _topicService.DeleteFromAsync(topic.AgentId, topic.TopicId, topic.ChatId, entryId, lastSeen));

    // The message's own files go with the edited words; the composer may hold something else entirely.
    public async Task HandleEditAndRerunAsync(string topicId, string entryId, string text)
    {
        var original = _messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId, [])
            .FirstOrDefault(m => m.EntryId == entryId);
        var putAside = await RewriteAsync(topicId, (topic, lastSeen) =>
            _topicService.PutAsideFromAsync(topic.AgentId, topic.TopicId, topic.ChatId, entryId, lastSeen));
        if (putAside)
        {
            _dispatcher.Dispatch(new SendMessage(topicId, text, original?.Attachments ?? []));
        }
    }

    public Task<bool> HandleEditInPlaceAsync(string topicId, string entryId, string text) =>
        RewriteAsync(topicId, (topic, lastSeen) =>
            _topicService.EditInPlaceAsync(topic.AgentId, topic.TopicId, topic.ChatId, entryId, text, lastSeen));

    // The last person's message is answered again: its reply is put aside, then the message goes as itself.
    public async Task HandleRerollAsync(string topicId, AgentConfigPatch? configPatch)
    {
        var asked = _messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId, [])
            .LastOrDefault(m => m.Role == "user");
        if (asked?.EntryId is not { } entryId)
        {
            return;
        }

        var putAside = await RewriteAsync(topicId, (topic, lastSeen) =>
            _topicService.PutAsideReplyAsync(topic.AgentId, topic.TopicId, topic.ChatId, entryId, lastSeen));

        // By the name the history gives it now: a conversation from before entry ids was stamped by the
        // rewrite, and the legacy name the page held names nothing any more.
        var named = _messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId, [])
            .LastOrDefault(m => m.Role == "user")?.EntryId;
        if (putAside && named is not null)
        {
            _dispatcher.Dispatch(new SendRerun(topicId, asked.Content, asked.Attachments ?? [], named, configPatch));
        }
    }

    // The reply is left cut off after the call, then carried on as any that was cut off.
    public async Task HandleContinueFromCallAsync(string topicId, string entryId, string callId)
    {
        var putAside = await RewriteAsync(topicId, (topic, lastSeen) =>
            _topicService.PutAsideAfterCallAsync(topic.AgentId, topic.TopicId, topic.ChatId, entryId, callId, lastSeen));
        if (putAside)
        {
            _dispatcher.Dispatch(new ContinueReply(topicId));
        }
    }

    // The fork is opened at once; forked from a person's message, its words wait in the composer.
    public async Task HandleForkAsync(string topicId, string entryId)
    {
        if (_topicsStore.State.Find(topicId) is not { } topic)
        {
            return;
        }

        try
        {
            var forked = await _topicService.ForkAsync(topic.AgentId, topic.TopicId, topic.ChatId, entryId);
            if (!forked.IsLive)
            {
                _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
                return;
            }

            var fork = Models.StoredTopic.FromMetadata(forked.Value!.Topic);

            // A fork of another person's topic, made while the list shows theirs, is the forker's: the
            // list moves to theirs, as for a conversation they start there.
            TopicListMoves.ToTheStartersOwn(fork, _topicsStore.State, _dispatcher);
            _dispatcher.Dispatch(new AddTopic(fork));
            _dispatcher.Dispatch(new SelectTopic(fork.TopicId));
            if (forked.Value.ComposerText is { Length: > 0 } text)
            {
                _dispatcher.Dispatch(new OfferComposerText(text));
            }
        }
        catch (HubException refused)
        {
            _dispatcher.Dispatch(new ShowError(HubRefusal.MessageOf(refused)));
        }
    }

    public Task<bool> HandleSwitchVersionAsync(string topicId, string slot, int index) =>
        RewriteAsync(topicId, (topic, lastSeen) =>
            _topicService.SwitchVersionAsync(topic.AgentId, topic.TopicId, topic.ChatId, slot, index, lastSeen));

    public async Task HandleHistoryChangedAsync(string topicId)
    {
        lock (_ownEchoes)
        {
            if (_ownEchoes.GetValueOrDefault(topicId) > 0)
            {
                _ownEchoes[topicId]--;
                return;
            }
        }

        if (!_messagesStore.State.For(topicId).IsLoaded)
        {
            lock (_changedBeforeRead)
            {
                _changedBeforeRead.Add(topicId);
            }
        }
        else
        {
            await ReloadOnceNothingIsReadAsync(topicId);
        }
    }

    private async Task ReadAgainIfChangedBeforeAsync(string topicId)
    {
        bool changed;
        lock (_changedBeforeRead)
        {
            changed = _changedBeforeRead.Remove(topicId);
        }

        if (changed)
        {
            await ReloadOnceNothingIsReadAsync(topicId);
        }
    }

    // A topic holding a stream is not read over it, and is not left unread either: a page that opens a
    // conversation holds it as one being resumed for as long as it asks the hub whether a reply is in
    // flight, and the word that came while it asked was dropped for a reply that was never there. The
    // conversation is read once whatever holds the topic has let it go; a reply waiting for its wire holds
    // it until a resume claims it, which reads the conversation itself.
    private async Task ReloadOnceNothingIsReadAsync(string topicId)
    {
        while (_topicStreams.Snapshot(topicId) is { HasStream: true } held)
        {
            if (held is not { AwaitsItsWire: false, Completion: { IsCompleted: false } over })
            {
                return;
            }

            await over;
        }

        // The agent keeps a turn a moment after its stream ends: a read that does not hold a reply the page
        // has just drawn is one made in that moment, and drawn it would take the reply off the page.
        foreach (var wait in _keptWithin)
        {
            await Task.Delay(wait);
            if (await ReloadAsync(topicId, unlessItLacksAReplyDrawn: true))
            {
                return;
            }
        }

        await ReloadAsync(topicId);
    }

    private static readonly TimeSpan[] _keptWithin =
        [TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4)];

    // Whether the rewrite was made.
    private async Task<bool> RewriteAsync(
        string topicId, Func<Models.StoredTopic, string?, Task<HubResult<Nothing>>> rewrite)
    {
        if (_topicsStore.State.Find(topicId) is not { } topic)
        {
            return false;
        }

        // Counted before the call: the hub tells the audience before it answers its caller.
        var made = false;
        Expect(topicId, +1);
        try
        {
            if (!(await rewrite(topic, LastSeen(topicId))).IsLive)
            {
                Expect(topicId, -1);
                _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
                return false;
            }

            made = true;
        }
        catch (HubException refused)
        {
            Expect(topicId, -1);
            _dispatcher.Dispatch(new ShowError(HubRefusal.MessageOf(refused)));
        }

        // Refused or not, the page shows what the server holds: a refusal for a line that moved on is
        // answered by showing the line as it is, and a rewrite before a turn is shown before the turn.
        await ReloadAsync(topicId);
        return made;
    }

    private void Expect(string topicId, int echoes)
    {
        lock (_ownEchoes)
        {
            _ownEchoes[topicId] = Math.Max(0, _ownEchoes.GetValueOrDefault(topicId) + echoes);
        }
    }

    private string? LastSeen(string topicId) =>
        _messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId, []).LastOrDefault(m => m.EntryId is not null)?.EntryId;

    // Whether the conversation was read, or there is nothing more to wait for.
    private async Task<bool> ReloadAsync(string topicId, bool unlessItLacksAReplyDrawn = false)
    {
        if (_topicsStore.State.Find(topicId) is not { } topic)
        {
            return true;
        }

        var history = await _topicService.GetHistoryAsync(topic.AgentId, topic.ChatId, topic.ThreadId);
        if (!history.IsLive)
        {
            return true;
        }

        if (unlessItLacksAReplyDrawn && _messagesStore.State.For(topicId).DrewAReplyMissingFrom(history.Value!))
        {
            return false;
        }

        _dispatcher.Dispatch(MessagesLoaded.Of(topicId, history.Value!));
        return true;
    }

    public void Dispose()
    {
        foreach (var registration in _registrations)
        {
            registration.Dispose();
        }
    }
}
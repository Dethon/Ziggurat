using System.Reactive.Disposables;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Helpers;
using WebChat.Client.Models;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Queue;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// The side chats of the open conversation: which there are, one opened beside it, and one closed again. From there a
// side chat on screen is opened, followed, read and written in as any conversation is.
public sealed class SideChatEffect : IDisposable
{
    public const string NothingAsked = "Side chat";

    private const int Attempts = 6;

    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topics;
    private readonly MessagesStore _messages;
    private readonly StreamingStore _streaming;
    private readonly QueueStore _queue;
    private readonly ComposerStore _composer;
    private readonly ITopicService _topicService;
    private readonly IStreamResumeService _streamResumeService;
    private readonly IChatLiveConnection _liveConnection;
    private readonly ILogger<SideChatEffect> _logger;
    private readonly CompositeDisposable _registrations;

    // The main chats one is being opened beside: a press repeated meanwhile is the same press.
    private readonly HashSet<string> _starting = [];

    // By main chat, the side chat it has open, to know what a change of it closed.
    private readonly Dictionary<string, string> _open = [];

    public SideChatEffect(
        Dispatcher dispatcher,
        TopicsStore topics,
        MessagesStore messages,
        StreamingStore streaming,
        QueueStore queue,
        ComposerStore composer,
        ConnectionStore connection,
        ITopicService topicService,
        IStreamResumeService streamResumeService,
        IChatLiveConnection liveConnection,
        ILogger<SideChatEffect> logger)
    {
        _dispatcher = dispatcher;
        _topics = topics;
        _messages = messages;
        _streaming = streaming;
        _queue = queue;
        _composer = composer;
        _topicService = topicService;
        _streamResumeService = streamResumeService;
        _liveConnection = liveConnection;
        _logger = logger;
        _registrations =
        [
            // One only just begun has none.
            dispatcher.RegisterHandler<SelectTopic>(a =>
            {
                if (a is { TopicId: { } topicId, Begun: false })
                {
                    LoadAsync(topicId, a.SideChatId).LogFaults(logger, nameof(SelectTopic));
                }
            }),
            connection.BecameLiveAgain.Subscribe(_ =>
            {
                if (topics.State.SelectedTopicId is { } topicId)
                {
                    LoadAsync(topicId).LogFaults(logger, nameof(ConnectionStore.BecameLiveAgain));
                }
            }),
            dispatcher.RegisterHandler<StartSideChat>(a => StartAsync(a).LogFaults(logger, nameof(StartSideChat))),
            dispatcher.RegisterHandler<OpenSideChat>(a =>
            {
                var before = _open.GetValueOrDefault(a.TopicId);
                _open[a.TopicId] = a.SideChatId;
                if (before != a.SideChatId)
                {
                    DeleteIfNeverUsed(before);
                }
            }),
            dispatcher.RegisterHandler<CloseSideChat>(a =>
            {
                if (_open.Remove(a.TopicId, out var closed))
                {
                    DeleteIfNeverUsed(closed);
                }
            })
        ];
    }

    // toOpen: one named before the page knew of any, as a tapped notification does.
    private async Task LoadAsync(string mainTopicId, string? toOpen = null)
    {
        if (_topics.State.Find(mainTopicId) is not { } main)
        {
            return;
        }

        HubResult<TopicPage> answered;
        try
        {
            answered = await _topicService.GetSideChatsAsync(main.AgentId, main.TopicId, main.ChatId);
        }
        catch (HubException refused)
        {
            _logger.LogInformation("Side chats of topic {TopicId} not read: {Reason}", mainTopicId, refused.Message);
            return;
        }

        if (answered is not { IsLive: true, Value: { } page })
        {
            return;
        }

        IReadOnlyList<StoredTopic> sides = [.. page.Topics.Select(StoredTopic.FromMetadata)];
        _dispatcher.Dispatch(new SideChatsLoaded(mainTopicId, sides));
        if (toOpen is not null && sides.Any(side => side.TopicId == toOpen))
        {
            _dispatcher.Dispatch(new OpenSideChat(mainTopicId, toOpen));
        }

        TopicPageStreams.ResumeReported(sides, page.LiveTopicIds, _streamResumeService, _logger);
    }

    private async Task StartAsync(StartSideChat asked)
    {
        if (_topics.State.Find(asked.TopicId) is not { SideOf: null } main || !_starting.Add(main.TopicId))
        {
            return;
        }

        // A quote is no message yet, so the main chat's files are not for it.
        var files = asked.Words is null ? [] : TakenFromTheMainChatsComposer(main.TopicId);
        string? refusal = null;
        try
        {
            if (await AskAsync(main, asked, files) is { } started)
            {
                Show(main, asked, started);
                return;
            }
        }
        catch (HubException refused)
        {
            refusal = HubRefusal.MessageOf(refused);
        }
        finally
        {
            _starting.Remove(main.TopicId);
        }

        _dispatcher.Dispatch(new ShowError(refusal ?? NotLiveToast.Message));
        if (asked.Typed is not null || files.Count > 0)
        {
            _dispatcher.Dispatch(new WordsGivenBack(
                main.TopicId, [new ReturnedMessage(Guid.NewGuid().ToString("N"), asked.Typed ?? "", files, null)]));
        }
    }

    // Asked again under the same id once the connection is back, as a new conversation is (NewConversation): the hub
    // answers with the one it opened, where it had. Null when the connection did not come back.
    private async Task<StartedSideChat?> AskAsync(
        StoredTopic main, StartSideChat asked, IReadOnlyList<AttachmentReference> files)
    {
        var sideTopicId = ConversationIdGenerator.NewTopicId();
        var name = asked.Words is { } words ? NewConversation.NamedAfter(words) : NothingAsked;
        var answered = await askAsync();
        for (var again = 1; !answered.IsLive && again < Attempts && await _liveConnection.EnsureLiveAsync(); again++)
        {
            answered = await askAsync();
        }

        return answered is { IsLive: true, Value: { } started } ? started : null;

        Task<HubResult<StartedSideChat>> askAsync() => _topicService.StartSideChatAsync(
            main.AgentId, main.TopicId, main.ChatId, sideTopicId, name, files);
    }

    private void Show(StoredTopic main, StartSideChat asked, StartedSideChat started)
    {
        var side = StoredTopic.FromMetadata(started.Topic);
        side.NameIsAStandIn = asked.Words is null;
        _dispatcher.Dispatch(new AddTopic(side));

        // Known empty, so its opening reads nothing over the words sent straight after.
        _dispatcher.Dispatch(new MessagesLoaded(side.TopicId, []));
        _dispatcher.Dispatch(new OpenSideChat(main.TopicId, side.TopicId));
        if (asked.Quote is { } quote)
        {
            _dispatcher.Dispatch(new OfferComposerText(side.TopicId, quote, TextPlacement.Below));
        }

        if (asked.Words is { } words)
        {
            _dispatcher.Dispatch(new SendMessage(side.TopicId, words, started.Files));
        }
    }

    // By local id, so a file still on its way stays in the composer.
    private IReadOnlyList<AttachmentReference> TakenFromTheMainChatsComposer(string mainTopicId)
    {
        var leaving = ComposerSelectors.Ready(_composer.State.For(mainTopicId));
        if (leaving.Count > 0)
        {
            _dispatcher.Dispatch(new ClearAttachments(mainTopicId, [.. leaving.Select(a => a.LocalId)]));
        }

        return ComposerSelectors.References(leaving) ?? [];
    }

    // One nothing was ever said in is nothing to come back to.
    private void DeleteIfNeverUsed(string? sideTopicId)
    {
        if (_topics.State.Find(sideTopicId) is { MessageCount: 0 } side
            && _messages.State.For(side.TopicId).Messages.Count == 0
            && !_streaming.State.StreamingTopics.Contains(side.TopicId)
            && _queue.State.ByTopic.GetValueOrDefault(side.TopicId) is null or { Items.Count: 0 }
            && _composer.State.HeldFor(side.TopicId) is null)
        {
            _dispatcher.Dispatch(new RemoveTopic(side.TopicId, side.AgentId, side.ChatId, side.ThreadId));
        }
    }

    public void Dispose() => _registrations.Dispose();
}
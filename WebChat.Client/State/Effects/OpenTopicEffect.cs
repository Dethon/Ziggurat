using System.Reactive.Linq;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// The conversation on screen is remembered for the window, and the app loaded again in it opens it
// again. The agent's login link, the account page and sign-in are full loads away from the app, and an
// installed app has no address bar to say where it was: coming back landed on the list, away from the
// conversation the agent's reply was arriving in. Only the first list the app loads reopens anything,
// so a later reload of the list never takes the person somewhere they did not ask to go. An address
// naming a conversation — a notification tapped — is what the person asked to see, so it wins over the
// remembered one; if the list does not hold it, nothing opens rather than something else.
public sealed class OpenTopicEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topics;
    private readonly MessagesStore _messages;
    private readonly SpaceStore _space;
    private readonly IOpenTopicMemory _memory;
    private readonly ILaunchLink _launch;
    private readonly IDisposable _selected;
    private readonly IDisposable _newAsked;
    private readonly IDisposable _left;
    private readonly IDisposable _loaded;
    private int _reopened;

    public OpenTopicEffect(
        Dispatcher dispatcher, TopicsStore topics, MessagesStore messages, SpaceStore space, IOpenTopicMemory memory, ILaunchLink launch,
        OpenConversation openConversation, ILogger<OpenTopicEffect> logger)
    {
        _launch = launch;
        _dispatcher = dispatcher;
        _topics = topics;
        _messages = messages;
        _space = space;
        _memory = memory;
        _selected = dispatcher.RegisterHandler<SelectTopic>(action =>
            _memory.RememberAsync(_space.State.CurrentSlug, action.TopicId).AsTask().LogFaults(logger, nameof(SelectTopic)));
        // A new conversation asked for is nothing to come back to until its first message opens it.
        _newAsked = dispatcher.RegisterHandler<CreateNewTopic>(_ =>
            _memory.RememberAsync(_space.State.CurrentSlug, null).AsTask().LogFaults(logger, nameof(CreateNewTopic)));
        // Nor is one left with its agent or its space, or taken away, what the window opens on again.
        _left = openConversation.Left.Where(left => left.TopicId is not null).Subscribe(left =>
            _memory.RememberAsync(left.Space, null).AsTask().LogFaults(logger, nameof(OpenConversation)));
        _loaded = dispatcher.RegisterHandler<TopicsLoaded>(action =>
            ReopenAsync(action).LogFaults(logger, nameof(TopicsLoaded)));
    }

    private async Task ReopenAsync(TopicsLoaded loaded)
    {
        if (Interlocked.Exchange(ref _reopened, 1) == 1)
        {
            return;
        }

        var asked = _launch.Topic;
        _launch.Spend();

        // A conversation drawn from the last visit is on screen and was never opened: no session is
        // behind it and what it shows is the device's copy. The first list the hub answers is the first
        // moment it can be opened, as a tap on its row would, which reads it again.
        if (_topics.State.SelectedTopicId is { } shown
            && (_topics.State.SelectionRestored || _messages.State.RestoredTopics.Contains(shown)))
        {
            _dispatcher.Dispatch(new SelectTopic(shown));
            return;
        }

        // A new conversation asked for before this list is the last thing the person asked.
        if (_topics.State.SelectedTopicId is not null
            || _topics.State.NewConversationOpen
            || (asked?.TopicId ?? await _memory.RecallAsync(_space.State.CurrentSlug)) is not { } topicId
            || loaded.Topics.All(t => t.TopicId != topicId))
        {
            return;
        }

        _dispatcher.Dispatch(new SelectTopic(topicId, SideChatId: asked?.SideChatId));
    }

    public void Dispose()
    {
        _selected.Dispose();
        _newAsked.Dispose();
        _left.Dispose();
        _loaded.Dispose();
    }
}
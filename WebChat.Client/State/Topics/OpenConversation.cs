using System.Reactive.Linq;
using System.Reactive.Subjects;
using WebChat.Client.State.Space;

namespace WebChat.Client.State.Topics;

// The conversation on screen, and the one telling of its being left: for another, for a new one, with its agent
// or its space, or taken away. Whoever holds something meant for it alone (an open microphone, what the window
// opens on) listens here and never to the actions that leave it, which are many: voice mode heard only a row
// tapped, and went on listening into whatever "+" or another agent opened.
public sealed class OpenConversation : IDisposable
{
    // Its topic is null until its first words or a file make one.
    public sealed record Place(string Space, string? AgentId, string? TopicId);

    private readonly TopicsStore _topics;
    private readonly SpaceStore _space;
    private readonly Subject<Place> _left = new();
    private readonly IDisposable _registration;
    private Place _shown;

    // Registered after both stores' own handlers, since it is built from them: what it compares is what they
    // made of the action.
    public OpenConversation(Dispatcher dispatcher, TopicsStore topics, SpaceStore space)
    {
        _topics = topics;
        _space = space;
        _shown = new Place(space.State.CurrentSlug, topics.State.SelectedAgentId, topics.State.SelectedTopicId);
        _registration = dispatcher.RegisterCatchAll(_ => Look());
    }

    public Place Shown => _shown;

    public IObservable<Place> Left => _left.AsObservable();

    // A space picked is not opened until the hub has joined the page to it, which names it.
    private Place Now() => new(
        _space.State.Named ? _space.State.CurrentSlug : _shown.Space,
        _topics.State.SelectedAgentId, _topics.State.SelectedTopicId);

    private void Look()
    {
        var was = _shown;
        _shown = Now();
        if (was != _shown && !IsFirstShown(was) && !IsBegun(was))
        {
            _left.OnNext(was);
        }
    }

    // Until the page has an agent there is nothing on it to leave.
    private static bool IsFirstShown(Place was) => was.AgentId is null;

    private bool IsBegun(Place was) =>
        was.TopicId is null && _topics.State.SelectionBegun && was == _shown with { TopicId = null };

    public void Dispose()
    {
        _registration.Dispose();
        _left.Dispose();
    }
}
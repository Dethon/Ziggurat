using System.Reactive.Disposables;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.Effects;

// A notification goes once what it told of has been seen, where it used to wait in the tray to be swiped
// away. A conversation on screen has been: opened, or showing as the page is looked at again (a phone
// woken on it opens nothing). Any other is read when a row handed to the store says so, which is how a
// reply read on another device goes from this one: the list as the app comes back, its top read again,
// the hub's word of a change, and the page's own change to a row the person has in hand. Only a row as
// it is handed over is taken at its word, never the ones the store already holds: what a page woken
// from sleep holds is as old as its sleep, and a reply it never heard of is not read.
public sealed class ShownNotificationsEffect : IDisposable
{
    private readonly IShownNotifications _shown;
    private readonly ILogger<ShownNotificationsEffect> _logger;
    private readonly IDisposable _registrations;
    private readonly Lock _gate = new();
    private List<string> _read = [];

    public ShownNotificationsEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        IShownNotifications shown,
        ILogger<ShownNotificationsEffect> logger)
    {
        _shown = shown;
        _logger = logger;
        _registrations = new CompositeDisposable(
            dispatcher.RegisterHandler<SelectTopic>(action =>
            {
                if (action.TopicId is not null)
                {
                    CloseForWhatIsOnScreen(nameof(SelectTopic));
                }
            }),
            dispatcher.RegisterHandler<OpenSideChat>(action =>
                shown.CloseForAsync(action.SideChatId).LogFaults(logger, nameof(OpenSideChat))),
            dispatcher.RegisterHandler<PageVisible>(_ => CloseForWhatIsOnScreen(nameof(PageVisible))),
            dispatcher.RegisterHandler<TopicsLoaded>(action => HandedOver(action.Topics)),
            dispatcher.RegisterHandler<UpdateTopic>(action => HandedOver([action.Topic])));

        void CloseForWhatIsOnScreen(string moment) =>
            topicsStore.State.OnScreen.ToList().ForEach(topic => shown.CloseForAsync(topic).LogFaults(logger, moment));
    }

    // The top of a list read again comes a row at a time: the rows of one turn are asked about together.
    private void HandedOver(IReadOnlyList<StoredTopic> topics)
    {
        var read = topics.Where(topic => topic.UnreadCount == 0).Select(topic => topic.TopicId).ToList();
        if (read.Count == 0)
        {
            return;
        }

        bool first;
        lock (_gate)
        {
            first = _read.Count == 0;
            _read.AddRange(read);
        }

        if (first)
        {
            CloseRepliesOfTheReadAsync().LogFaults(_logger, "read conversations");
        }
    }

    private async Task CloseRepliesOfTheReadAsync()
    {
        await Task.Yield();
        List<string> read;
        lock (_gate)
        {
            (read, _read) = (_read, []);
        }

        await _shown.CloseRepliesForAsync([.. read.Distinct()]);
    }

    public void Dispose() => _registrations.Dispose();
}
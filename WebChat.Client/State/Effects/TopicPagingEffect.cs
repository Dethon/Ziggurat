using System.Reactive.Disposables;
using WebChat.Client.Extensions;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.Effects;

// How much of the list each thing the person does to it, or hears of, reads (TopicListReader).
public sealed class TopicPagingEffect : IDisposable
{
    private readonly CompositeDisposable _registrations;

    public TopicPagingEffect(Dispatcher dispatcher, TopicListReader list, ILogger<TopicPagingEffect> logger)
    {
        _registrations = new CompositeDisposable(
            dispatcher.RegisterHandler<LoadMoreTopics>(
                _ => list.ReadFurtherAsync().LogFaults(logger, nameof(LoadMoreTopics))),
            dispatcher.RegisterHandler<ShowArchivedTopics>(
                _ => list.ReadFromTopAsync().LogFaults(logger, nameof(ShowArchivedTopics))),
            dispatcher.RegisterHandler<FilterTopics>(
                _ => list.ReadFromTopAsync().LogFaults(logger, nameof(FilterTopics))),
            dispatcher.RegisterHandler<SearchTopics>(_ => list.ReadFromTopOnceTypingPauses()),
            dispatcher.RegisterHandler<RefreshTopicList>(
                _ => list.RefreshNewestAsync().LogFaults(logger, nameof(RefreshTopicList))),
            // A page looked at again whose connection held through its time away is told nothing by that, and
            // what it holds is as old as the last thing it heard: it asks. One whose connection did not hold
            // is answered nothing here, and catches up as it becomes live (ReconnectionEffect).
            dispatcher.RegisterHandler<PageVisible>(
                _ => list.RefreshNewestAsync().LogFaults(logger, nameof(PageVisible))));
    }

    public void Dispose() => _registrations.Dispose();
}
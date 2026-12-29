using System.Reactive.Disposables;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

// The moments a page may have missed what the hub told about a topic it shows, the open conversation or the side
// chat beside it: opening it, since a push reaches a page only from when it arrived, and coming back live on it (a
// phone asleep), which opens nothing. Shared so whatever catches up on a topic asks at the same moments.
public static class ShownTopicCatchUp
{
    public static IDisposable Subscribe(
        Dispatcher dispatcher, TopicsStore topics, ConnectionStore connection, Action<string, string> catchUp)
    {
        return new CompositeDisposable(
            dispatcher.RegisterHandler<SelectTopic>(a =>
            {
                if (a.TopicId is not null)
                {
                    CatchUpOnScreen(nameof(SelectTopic));
                }
            }),
            dispatcher.RegisterHandler<OpenSideChat>(a =>
            {
                if (topics.State.IsOnScreen(a.SideChatId))
                {
                    catchUp(a.SideChatId, nameof(OpenSideChat));
                }
            }),
            connection.BecameLiveAgain.Subscribe(_ => CatchUpOnScreen(nameof(ConnectionStore.BecameLiveAgain))));

        void CatchUpOnScreen(string moment) =>
            topics.State.OnScreen.ToList().ForEach(topicId => catchUp(topicId, moment));
    }
}
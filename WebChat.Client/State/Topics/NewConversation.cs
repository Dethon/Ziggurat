using WebChat.Client.Contracts;
using WebChat.Client.Models;

namespace WebChat.Client.State.Topics;

public static class NewConversation
{
    private const int Attempts = 6;

    // Whether the hub has the new topic: true once started and saved, false if it refused to start it, null if a
    // call could not be made and the connection did not come back. Shown only once it is true: no other call makes
    // a new topic the hub's, so one shown over a save a renewal cut off was a row no list would hold again, its
    // turn's words lost with it once the page reloaded.
    //
    // A renewal (anybody's access changing in the household starts one) cuts a call off without saying whether the
    // hub had it, and a save it had left a conversation the person was told had not gone through: sending again
    // made a second. Starting and saving a topic whose id is chosen here are the same made once or twice (a second
    // save is its owner naming it what it is), so they are made again once the connection is back. More than once:
    // access changes come in bursts, and the renewal after the one waited out cut the second try off as it had the
    // first.
    public static async Task<bool?> BeginAsync(
        StoredTopic topic, IChatSessionService sessionService, ITopicService topicService, IChatLiveConnection liveConnection)
    {
        var begun = await TryAsync(topic, sessionService, topicService);
        for (var again = 1; begun is null && again < Attempts && await liveConnection.EnsureLiveAsync(); again++)
        {
            begun = await TryAsync(topic, sessionService, topicService);
        }

        return begun;
    }

    private static async Task<bool?> TryAsync(
        StoredTopic topic, IChatSessionService sessionService, ITopicService topicService)
    {
        var started = await sessionService.StartSessionAsync(topic);
        if (!started.IsLive)
        {
            return null;
        }

        if (!started.Value)
        {
            return false;
        }

        return (await topicService.SaveTopicAsync(topic.ToMetadata(), isNew: true)).IsLive ? true : null;
    }
}
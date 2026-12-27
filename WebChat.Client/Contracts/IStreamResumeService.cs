using WebChat.Client.Models;

namespace WebChat.Client.Contracts;

// How a page follows a topic's reply, whoever asked for it: it asks the hub how far the reply has got, shows that,
// and reads the rest off the topic's stream.
public interface IStreamResumeService
{
    // Takes up whatever reply runs on the topic, if one does.
    //
    // wasAway: the page heard nothing for a while, so what it shows of the topic is that old: the
    // conversation is read again, and drawn in one step with the reply it may be running.
    Task TryResumeStreamAsync(StoredTopic topic, bool wasAway = false);

    // The hub said a reply started on the topic, on the stream `started` numbers (null: it did not say). Followed
    // unless this page asked after that one already; one over before it could be asked after is read from the history.
    Task FollowAsync(StoredTopic topic, long? started);

    // Reads the history and names what the page drew, putting in any turn no wire brought here.
    Task CatchUpWithHistoryAsync(StoredTopic topic);
}
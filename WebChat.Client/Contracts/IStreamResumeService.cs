using WebChat.Client.Models;

namespace WebChat.Client.Contracts;

public interface IStreamResumeService
{
    // toldOfATurn: the hub said a turn started on it, so a page that finds nothing left to follow
    // missed that turn and reads it from the history instead.
    //
    // wasAway: the page heard nothing for a while, so what it shows of the topic is that old: the
    // conversation is read again, and drawn in one step with the reply it may be running.
    Task TryResumeStreamAsync(StoredTopic topic, bool toldOfATurn = false, bool wasAway = false);
}
namespace WebChat.Client.Contracts;

// The notifications this device is showing for conversations. Nothing is taken from under a page nobody is
// looking at: a reply that ended behind another app is what its notification is for.
public interface IShownNotifications
{
    // The conversation is on screen, and whatever its notification told of is there to see.
    Task CloseForAsync(string topicId);

    // Read, here or on another of the person's devices: a finished reply's has been seen. An ask's waits
    // for its answer however far its conversation was read, and stays.
    Task CloseRepliesForAsync(IReadOnlyCollection<string> topicIds);
}
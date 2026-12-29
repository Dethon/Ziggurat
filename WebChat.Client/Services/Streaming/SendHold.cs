using WebChat.Client.Contracts;
using WebChat.Client.State;
using WebChat.Client.State.Composer;

namespace WebChat.Client.Services.Streaming;

// How long a send outlasts a connection that is not live before its words go back to the composer. Most
// interruptions are a rebuild of a couple of seconds, which the person then never hears of; one that outlasts this
// is worth telling, and words sent much later than they were written are not what was asked.
internal sealed class SendHold(IChatLiveConnection connection, IDispatcher dispatcher, TimeProvider time)
{
    public static readonly TimeSpan For = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    // Runs `go` each time the connection is live until it answers true. False when that did not happen in time.
    // waiting: the words to say are waiting, where the page draws them nowhere yet, in topicId's composer.
    public async Task<bool> OutlastAsync(Func<Task<bool>> go, string topicId, string? waiting = null)
    {
        if (waiting is not null)
        {
            dispatcher.Dispatch(new SendHeld(topicId, waiting));
        }

        try
        {
            var deadline = time.GetUtcNow() + For;
            while (!(await connection.EnsureLiveAsync() && await go()))
            {
                if (time.GetUtcNow() >= deadline)
                {
                    return false;
                }

                await Task.Delay(RetryDelay, time);
            }

            return true;
        }
        finally
        {
            if (waiting is not null)
            {
                dispatcher.Dispatch(new SendHoldEnded(topicId));
            }
        }
    }
}
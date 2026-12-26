using WebChat.Client.Contracts;

namespace WebChat.Client.State.Connection;

// What a press asks of the hub while the connection is being renewed: the renewal is waited out and the hub
// asked once more, since it is mostly over before the person has said a word. For what a person speaks into: a
// microphone already open loses their words to a refusal.
public sealed class AskAcrossRenewal(ConnectionStore connection, TimeProvider clock)
{
    // Most of it is time nobody waits on, the person speaking meanwhile; past it they are told.
    public static readonly TimeSpan LiveAgainWithin = TimeSpan.FromSeconds(15);

    public async Task<HubResult<T>> AskAsync<T>(Func<Task<HubResult<T>>> ask)
    {
        var epoch = connection.State.Epoch;
        var answered = await ask();
        return !answered.IsLive && await LiveAgainAsync(epoch) ? await ask() : answered;
    }

    // Whether the connection became live again since the epoch the failed call was made in.
    private async Task<bool> LiveAgainAsync(int epoch)
    {
        var live = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watching = connection.StateObservable
            .Subscribe(state =>
            {
                if (state.Status == ConnectionStatus.Connected && state.Epoch > epoch)
                {
                    live.TrySetResult();
                }
            });
        try
        {
            await live.Task.WaitAsync(LiveAgainWithin, clock);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
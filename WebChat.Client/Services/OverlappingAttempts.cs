namespace WebChat.Client.Services;

// Tries something that may hang, or may only be slow, where nothing tells the two apart: another attempt is
// made beside one that has not ended, which is left to end, and the first to succeed is the answer. Dropping
// the first to make the next is what a hang wants and what a slow line cannot survive: six round trips make a
// hub connection, and every one of them was thrown away each time.
//
// Each wait is twice the last, so a line too thin for one attempt is not handed many at once.
internal sealed class OverlappingAttempts(TimeProvider timeProvider)
{
    public const int Most = 4;
    private static readonly TimeSpan _firstWait = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan _waitAfterFailure = TimeSpan.FromMilliseconds(500);

    // Throws what the last attempt failed with once `failuresAllowed` have and none is left running, at once
    // for a failure `isFinal` says no other attempt gets past, and a TimeoutException once the last has had
    // its wait too.
    public async Task<T> FirstAsync<T>(
        Func<CancellationToken, Task<T>> attempt,
        int failuresAllowed,
        Func<Exception, bool> isFinal,
        CancellationToken cancellationToken) where T : IAsyncDisposable
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var running = new List<Task<T>>();
        try
        {
            var (made, failures) = (0, 0);
            var next = Task.CompletedTask;
            while (true)
            {
                var ended = await Task.WhenAny([.. running, next]);
                if (ended == next)
                {
                    await next;
                    if (made == Most)
                    {
                        throw new TimeoutException($"None of {Most} attempts ended in time");
                    }

                    running.Add(attempt(over.Token));
                    next = Task.Delay(_firstWait * Math.Pow(2, made), timeProvider, over.Token);
                    made++;
                    continue;
                }

                var done = running.Single(task => task == ended);
                running.Remove(done);
                if (done.IsCompletedSuccessfully)
                {
                    return await done;
                }

                failures++;
                if (isFinal(done.Exception?.InnerException ?? new OperationCanceledException())
                    || (failures >= failuresAllowed && running.Count == 0))
                {
                    await done;
                }

                if (made < Most)
                {
                    next = Task.Delay(_waitAfterFailure, timeProvider, over.Token);
                }
            }
        }
        finally
        {
            await over.CancelAsync();
            running.ForEach(task => _ = LetGoAsync(task));
        }
    }

    // One that succeeds all the same, too late to be wanted, is let go; one that fails has let itself go.
    // Never waited for: an attempt slow to notice it is over would hold up the one that is live.
    public static async Task LetGoAsync<T>(Task<T> attempt) where T : IAsyncDisposable
    {
        try
        {
            await (await attempt).DisposeAsync();
        }
        catch
        {
            // It failed, which is what being let go amounts to.
        }
    }
}
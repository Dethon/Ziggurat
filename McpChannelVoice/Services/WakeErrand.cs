namespace McpChannelVoice.Services;

// Something a wake sets going for the reply it will lead to. Nothing waits for it or learns that it failed:
// the turn meets the same trouble next, and says it to whoever is waiting. One at a time, since two
// satellites waking together want the same thing done once.
internal sealed class WakeErrand(ILogger logger, string failure)
{
    private int _going;

    public void Start(Func<Task> errand)
    {
        if (Interlocked.Exchange(ref _going, 1) == 0)
        {
            _ = Task.Run(() => RunAsync(errand));
        }
    }

    private async Task RunAsync(Func<Task> errand)
    {
        try
        {
            await errand();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "{Failure}", failure);
        }
        finally
        {
            Volatile.Write(ref _going, 0);
        }
    }
}
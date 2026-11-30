namespace Mcp.Hosting.Tunnel;

// A change somebody may be waiting for. Whoever waits takes Next first, then looks, then awaits what it
// took: a change between the look and the wait completes that very task, so none is ever missed.
internal sealed class Pulse
{
    private TaskCompletionSource _next = Create();

    public Task Next => Volatile.Read(ref _next).Task;

    public void Fire() => Interlocked.Exchange(ref _next, Create()).TrySetResult();

    // Whoever waits goes on somewhere else, never inside the lock or the loop that fired it.
    private static TaskCompletionSource Create() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
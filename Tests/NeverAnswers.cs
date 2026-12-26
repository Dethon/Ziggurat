namespace Tests;

// The other side takes the call and never answers it: what is left is the caller hanging up, or an HttpClient's
// own timeout, which reaches its caller as a cancellation nobody asked for.
public sealed class NeverAnswers : HttpMessageHandler
{
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Once a call is waiting here.
    public Task Asked => _asked.Task;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        _asked.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        throw new InvalidOperationException("an endless wait ended");
    }
}
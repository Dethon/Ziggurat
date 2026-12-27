namespace WebChat.Client.Services.Streaming;

// The order a conversation's turns reach the hub in, which is the order they were asked for: each waits for the hub's
// answer to the one before it, and no conversation waits for another.
internal sealed class SendOrder
{
    private readonly Dictionary<string, Place> _last = [];

    // Held from the moment the person asks until the hub has answered, or the turn went nowhere (Dispose).
    public Place Take(string topicId)
    {
        lock (_last)
        {
            return _last[topicId] = new Place(this, topicId, _last.GetValueOrDefault(topicId)?.Left ?? Task.CompletedTask);
        }
    }

    public sealed class Place(SendOrder order, string topicId, Task before) : IDisposable
    {
        private readonly TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Done once every turn asked for before this one has its answer.
        public Task Before { get; } = before;

        internal Task Left => _left.Task;

        public void Dispose()
        {
            lock (order._last)
            {
                if (ReferenceEquals(order._last.GetValueOrDefault(topicId), this))
                {
                    order._last.Remove(topicId);
                }
            }

            _left.TrySetResult();
        }
    }
}
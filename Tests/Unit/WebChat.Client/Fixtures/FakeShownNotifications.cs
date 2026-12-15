using WebChat.Client.Contracts;

namespace Tests.Unit.WebChat.Client.Fixtures;

public sealed class FakeShownNotifications : IShownNotifications
{
    private readonly List<string> _closed = [];

    // What was asked to go, in order: "any t1" for a conversation opened, "replies t1,t2" for ones read.
    public IReadOnlyList<string> Closed
    {
        get
        {
            lock (_closed)
            {
                return [.. _closed];
            }
        }
    }

    public Task CloseForAsync(string topicId) => Record($"any {topicId}");

    public Task CloseRepliesForAsync(IReadOnlyCollection<string> topicIds) =>
        Record($"replies {string.Join(",", topicIds)}");

    private Task Record(string asked)
    {
        lock (_closed)
        {
            _closed.Add(asked);
        }

        return Task.CompletedTask;
    }
}
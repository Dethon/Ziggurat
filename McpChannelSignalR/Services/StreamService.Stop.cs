using Domain.DTOs.Channel;

namespace McpChannelSignalR.Services;

// Stop, unshare and delete: what waited in a topic handed back to its senders, or forgotten.
public sealed partial class StreamService
{
    // Everything queued goes back to its sender before cancelTurn tells the agent (naming what went back),
    // so no turn ending meanwhile starts the next behind the cancel. Answers what went back, in queue order.
    public Task<IReadOnlyList<QueuedMessage>> StopAsync(
        string topicId, Func<IReadOnlyList<QueuedMessage>, Task> cancelTurn) =>
        InAgentOrderAsync(async () =>
        {
            var stopped = Stop(topicId);
            await cancelTurn(stopped);
            return stopped;
        });

    private IReadOnlyList<QueuedMessage> Stop(string topicId)
    {
        lock (_streamLock)
        {
            if (RunningOf(topicId) is not { } running)
            {
                CancelStream(topicId);
                return [];
            }

            IReadOnlyList<QueuedMessage> stopped =
                [.. running.Steers.Select(s => s.Message), .. running.Dispatching, .. running.Waiting];
            var topic = _topics[topicId];
            topic.Returned.AddRange(stopped);
            topic.LastStopped = new StoppedStream(running.Stream, stopped);
            CancelStream(topicId);
            return stopped;
        }
    }

    // Handed over once: whichever of the sender's pages asks first.
    public IReadOnlyList<QueuedMessage> TakeReturned(string topicId, Account by)
    {
        lock (_streamLock)
        {
            if (_topics.GetValueOrDefault(topicId) is not { } topic)
            {
                return [];
            }

            IReadOnlyList<QueuedMessage> theirs = [.. topic.Returned.Where(m => m.Sender.Principal.Account == by)];
            topic.Returned.RemoveAll(m => m.Sender.Principal.Account == by);
            DropIfEmpty(topicId, topic);
            return theirs;
        }
    }

    // A deleted topic: nothing said in it is kept, returned or unshared words included.
    public void Forget(string topicId)
    {
        lock (_streamLock)
        {
            CancelStream(topicId);
            _topics.Remove(topicId);
            _unshared.Values.ToList().ForEach(theirs => theirs.RemoveAll(m => m.Sender.TopicId == topicId));
            _unshared.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList().ForEach(k => _unshared.Remove(k));
        }
    }

    // Only the owner writes in it now. Others' waiting, dispatching (place given up) and returned
    // messages move to them by person, and any still being admitted follow (RunningQueue.PrivateTo).
    // A steer already sent is left to the agent.
    public Unsharing Unshare(string topicId, Account owner)
    {
        EndedStream? ended = null;
        List<QueuedMessage> moved = [];
        var queueChanged = false;
        lock (_streamLock)
        {
            if (_topics.GetValueOrDefault(topicId) is not { } topic)
            {
                return new Unsharing([], false);
            }

            if (topic.Running is { } running)
            {
                running.PrivateTo = owner;
                var waiting = TakeAll(running.Waiting, owner);
                var dispatching = TakeAll(running.Dispatching, owner);
                moved.AddRange([.. waiting, .. dispatching]);
                queueChanged = moved.Count > 0;
                if (queueChanged)
                {
                    _queueRevision++;
                }

                // A loop: every head pulled gives up its one place.
                foreach (var _ in dispatching)
                {
                    ended = GiveUpPlace(topicId, startsSteers: false) ?? ended;
                }
            }

            moved.AddRange(TakeAll(topic.Returned, owner));
            moved.ForEach(HandOver);
            DropIfEmpty(topicId, topic);
        }

        Announce(ended);
        return new Unsharing(moved, queueChanged);
    }

    // Shared again: a member's message admitted from now on is queued as anyone's.
    public void Reshare(string topicId)
    {
        lock (_streamLock)
        {
            if (RunningOf(topicId) is { } running)
            {
                running.PrivateTo = null;
            }
        }
    }

    // Handed over once: whichever of their pages asks first.
    public IReadOnlyList<QueuedMessage> TakeUnshared(Account by)
    {
        lock (_streamLock)
        {
            return _unshared.Remove(by, out var theirs) ? theirs : [];
        }
    }

    private static List<QueuedMessage> TakeAll(List<QueuedMessage> from, Account owner)
    {
        var others = from.Where(m => m.Sender.Principal.Account != owner).ToList();
        from.RemoveAll(others.Contains);
        return others;
    }

    private void HandOver(QueuedMessage message)
    {
        if (message.Sender.Principal.Account is not { } sender)
        {
            return;
        }

        if (!_unshared.TryGetValue(sender, out var theirs))
        {
            _unshared[sender] = theirs = [];
        }

        theirs.Add(message);
    }
}
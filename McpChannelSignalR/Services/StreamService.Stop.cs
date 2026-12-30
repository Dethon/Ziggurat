using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

public sealed partial class StreamService
{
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

            // One step for a writer: a turn says its first word on the stream before this, or is cut with it.
            lock (_writeLock)
            {
                _cutTurns.UnionWith(_streams[topicId].Turns);
                CancelStream(topicId);
            }

            return stopped;
        }
    }

    // The replies an agent was writing as its process died, each told so, ended and its queue handed back as a stop's is.
    // `waiting`: the conversations whose message the next agent finds waiting, which it will answer; and a turn no agent
    // was sent yet is sent to that one. `cancel` tells it what was handed back, ahead of whatever is sent after.
    // Blocking, for a caller inside that agent's first poll, before which it reads nothing: each step holding the order
    // to the agent is in memory.
    public IReadOnlyList<LostReply> EndLost(string told, Func<IReadOnlySet<string>> waiting, Action<LostReply> cancel)
    {
        List<(LostReply Reply, EndedStream? Ended)> lost;
        _agentOrder.Wait();
        try
        {
            lock (_streamLock)
            {
                var next = waiting();
                lost =
                [
                    .. _topics.Values.Select(t => t.Running).OfType<RunningQueue>().Where(WasSent).ToList()
                        .Select(running => (running, Session: SessionOf(running.Stream.TopicId)))
                        .Where(l => l.Session is not null && !next.Contains(l.Session.Identity.ConversationId))
                        .Select(l => EndLost(l.running, l.Session!, told))
                ];
            }

            lost.ForEach(l => cancel(l.Reply));
        }
        finally
        {
            _agentOrder.Release();
        }

        lost.ForEach(l => Announce(l.Ended));
        return [.. lost.Select(l => l.Reply)];
    }

    // Under _streamLock. A phone is told what happened, not the words the reply broke off at.
    private (LostReply Reply, EndedStream? Ended) EndLost(RunningQueue running, ChannelSession session, string told)
    {
        var topicId = running.Stream.TopicId;
        var aFires = running.RunningIsAFire;
        Write(topicId, new ChatStreamMessage { Error = told, IsComplete = true, AgentInitiated = aFires });
        Write(topicId, new ChatStreamMessage { IsComplete = true, MessageId = topicId, AgentInitiated = aFires });
        var ended = session.SpaceSlug is { } space
            ? new EndedStream(session, topicId, space, session.TopicName, [new ChatStreamMessage { Content = told }])
            : null;
        return (new LostReply(topicId, session, Stop(topicId)), ended);
    }

    // The stream's turn is with an agent: not a send still being admitted, nor a queued head still being vouched for.
    private bool WasSent(RunningQueue running) => _prompts.ContainsKey(running.Stream.TopicId) && running.Dispatching.Count == 0;

    private ChannelSession? SessionOf(string topicId) => sessionService.TryGetSession(topicId, out var session) ? session : null;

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
            _justOver.TryRemove(topicId, out _);
            _audiences.TryRemove(topicId, out _);
            _topics.Remove(topicId);
            _unshared.Values.ToList().ForEach(theirs => theirs.RemoveAll(m => m.Sender.TopicId == topicId));
            _unshared.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList().ForEach(k => _unshared.Remove(k));
        }
    }

    // Others' words move to them by person, and any still being admitted follow (RunningQueue.PrivateTo).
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
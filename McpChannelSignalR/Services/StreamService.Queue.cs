using System.Threading.Channels;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

// The queue behind a running stream: places held on it, enqueue, withdraw, and starting a dispatched head.
public sealed partial class StreamService
{
    // A send opens the topic's stream, or holds a pending place on the running one so it cannot end
    // during admission; the place is given up by Enqueue or Release, naming the stream it was held on.
    public (BroadcastChannel<ChatStreamMessage> Channel, CancellationToken Token, bool Opened, StreamKey Stream) OpenOrHold(
        string topicId, string prompt, string senderId, Account person, CancellationToken parentToken)
    {
        lock (_streamLock)
        {
            var opened = !_responseChannels.ContainsKey(topicId);
            var (channel, token) = opened
                ? GetOrCreateStream(topicId, prompt, senderId, parentToken)
                : (_responseChannels[topicId], TokenOf(topicId, parentToken));
            var running = RunningOf(topicId)!;
            if (opened)
            {
                running.RunningFor = person;
            }

            running.AddPending();
            return (channel, token, opened, running.Stream);
        }
    }

    // Null when nothing runs to queue behind.
    public StreamKey? Hold(string topicId)
    {
        lock (_streamLock)
        {
            if (RunningOf(topicId) is not { } running)
            {
                return null;
            }

            running.AddPending();
            return running.Stream;
        }
    }

    private CancellationToken TokenOf(string topicId, CancellationToken parentToken)
    {
        if (_cancellationTokens.TryGetValue(topicId, out var existing))
        {
            return existing.Token;
        }

        var linked = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        _cancellationTokens[topicId] = linked;
        return linked.Token;
    }

    // The held place becomes a message at the back of the queue, or, if a stop took that stream
    // meanwhile, is handed back with the rest of it; a stream opened since is no part of it.
    public Queueing Enqueue(StreamKey held, SenderSnapshot sender, TurnMessage turn)
    {
        EndedStream? ended;
        Queueing outcome;
        lock (_streamLock)
        {
            var message = QueuedMessage.Of(sender, turn, time.GetUtcNow());
            if (RunningOn(held) is not { } running)
            {
                return HandBackIfStopped(held, message);
            }

            outcome = running.PrivateTo is { } owner && message.Sender.Principal.Account != owner
                ? Queueing.Unshared
                : Queueing.Queued;
            if (outcome == Queueing.Unshared)
            {
                HandOver(message);
            }
            else
            {
                running.Waiting.Add(message);
                _queueRevision++;
            }

            ended = GiveUpPlace(held.TopicId, startsSteers: false);
        }

        Announce(ended);
        return outcome;
    }

    // Any other stream that went is a deleted topic's, with nobody to hand it to.
    private Queueing HandBackIfStopped(StreamKey held, QueuedMessage message)
    {
        if (_topics.GetValueOrDefault(held.TopicId) is not { LastStopped: { } stopped } topic || stopped.Stream != held)
        {
            return Queueing.NotRunning;
        }

        topic.Returned.Add(message);
        stopped.Add(message);
        return Queueing.Returned;
    }

    // The message was refused. Only on the stream it was held on: a stop took that one's places with it.
    public void Release(StreamKey held)
    {
        EndedStream? ended;
        lock (_streamLock)
        {
            if (RunningOn(held) is null)
            {
                return;
            }

            ended = GiveUpPlace(held.TopicId, startsSteers: false);
        }

        Announce(ended);
    }

    // The topic's queue now, in the order it will run.
    public QueueSnapshot QueueOf(string topicId)
    {
        lock (_streamLock)
        {
            var running = RunningOf(topicId);
            return new QueueSnapshot(
                [.. running?.Waiting ?? []], _queueRevision, running?.RunningFor?.UserId,
                [.. running?.Steers.Select(s => s.Message) ?? []]);
        }
    }

    public Withdrawal Withdraw(string topicId, string queuedId, Account by)
    {
        lock (_streamLock)
        {
            if (RefusalToTake(topicId, queuedId, by) is { } refusal)
            {
                return new WithdrawalRefused(refusal);
            }

            var running = RunningOf(topicId)!;
            var message = TakeOut(running, queuedId);
            return new Withdrawn(message, [.. running.Waiting]);
        }
    }

    // Null when it waits there and is theirs; one gone is told apart by where it went (sent, or handed
    // back by a stop), so a page that lost the race says the right thing.
    private string? RefusalToTake(string topicId, string queuedId, Account by)
    {
        var topic = _topics.GetValueOrDefault(topicId);
        if (topic?.Running?.Waiting.FirstOrDefault(m => m.Id == queuedId) is { } queued)
        {
            return queued.Sender.Principal.Account == by ? null : TopicRefusals.NotTheSenders;
        }

        return topic?.LastStopped is { } stopped && stopped.Returned(queuedId, out var sender)
            ? sender == by ? TopicRefusals.ReturnedToComposer : TopicRefusals.NotTheSenders
            : TopicRefusals.AlreadySent;
    }

    // Under _streamLock, the step a turn's end takes the head in: taken out or sent, never both.
    private QueuedMessage TakeOut(RunningQueue running, string queuedId)
    {
        var at = running.Waiting.FindIndex(m => m.Id == queuedId);
        var message = running.Waiting[at];
        running.Waiting.RemoveAt(at);
        _queueRevision++;
        return message;
    }

    public ChannelReader<QueuedTurn> Dispatches => _dispatches.Reader;

    public ChannelReader<QueueChange> QueueChanges => _queueChanges.Reader;

    // A topic with no live session has no page to tell.
    private void QueueChanged(string topicId)
    {
        if (sessionService.TryGetSession(topicId, out var session) && session is not null)
        {
            _queueChanges.Writer.TryWrite(new QueueChange(topicId, session));
        }
    }

    // False, nothing sent, when a stop came first; once started, a stop cancels it as the current turn.
    public Task<bool> StartAsync(QueuedTurn turn, Func<Task> start) =>
        InAgentOrderAsync(async () =>
        {
            if (!Start(turn))
            {
                return false;
            }

            await start();
            return true;
        });

    // A send that opened the stream starts only while that stream still runs: a stop during vouching
    // hands it back, never sends it behind the cancel with no stream to answer on.
    public Task<SendStart> StartSendAsync(StreamKey opened, SenderSnapshot sender, TurnMessage turn, Func<Task> start) =>
        InAgentOrderAsync(async () =>
        {
            lock (_streamLock)
            {
                if (RunningOn(opened) is null)
                {
                    return turn.RerunOf is null && !turn.Continuation
                           && HandBackIfStopped(opened, QueuedMessage.Of(sender, turn, time.GetUtcNow())) == Queueing.Returned
                        ? SendStart.Returned
                        : SendStart.Dropped;
                }
            }

            await start();
            return SendStart.Started;
        });

    private bool Start(QueuedTurn turn)
    {
        lock (_streamLock)
        {
            if (RunningOn(turn.Stream) is not { } running || running.Dispatching.RemoveAll(m => m.Id == turn.Message.Id) == 0)
            {
                return false;
            }

            running.RunningFor = turn.Message.Sender.Principal.Account!;
            _queueRevision++;
            return true;
        }
    }
}
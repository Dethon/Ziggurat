using System.Threading.Channels;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;

namespace McpChannelSignalR.Services;

public sealed partial class StreamService
{
    // The stream a send is made behind, asked as it arrives.
    public StreamKey? RunningNow(string topicId)
    {
        lock (_streamLock)
        {
            return RunningOf(topicId)?.Stream;
        }
    }

    // A held place keeps the running stream from ending during admission; Enqueue, StartSendAsync or Release
    // settles it. One opened says nothing of the send yet: refused, nobody but its sender hears of it.
    // `sentBehind`: a stop of that stream meanwhile was pressed after the send, which has no place then but goes back
    // with the rest of what the stop took (Enqueue).
    public HeldPlace OpenOrHold(string topicId, Account person, StreamKey? sentBehind = null)
    {
        lock (_streamLock)
        {
            if (sentBehind is { } behind && _topics.GetValueOrDefault(topicId)?.LastStopped?.Stream == behind)
            {
                return new HeldPlace(behind, Opened: false);
            }

            var opened = !_streams.TryGetValue(topicId, out var stream);
            stream ??= Open(topicId);
            var running = RunningOf(topicId)!;
            if (opened)
            {
                running.Runs(person);
            }

            running.AddPending();
            return new HeldPlace(running.Stream, opened);
        }
    }

    public HeldPlace? Hold(string topicId)
    {
        lock (_streamLock)
        {
            if (RunningOf(topicId) is not { } running)
            {
                return null;
            }

            running.AddPending();
            return new HeldPlace(running.Stream, Opened: false);
        }
    }

    // If a stop took the held stream meanwhile, handed back with the rest of it; a stream opened since is no part of it.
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

            outcome = running.IsClosedTo(sender) ? Queueing.Unshared : Queueing.Queued;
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

    // Only on the stream it was held on: a stop took that one's places with it.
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

    // One gone is told apart by where it went (sent, or handed back by a stop), so a page that lost the
    // race says the right thing.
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

    // Under _streamLock (chat-queue.md, "Withdrawal").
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

    // Null, nothing sent, when a stop came first; once started, a stop cancels it as the current turn.
    public Task<QueuedStart?> StartAsync(QueuedTurn turn, Func<Task<QueuedStart>> start) =>
        InAgentOrderAsync(async () => Start(turn) ? await start() : null);

    // The turn running on the stream, ended with what its person is told instead of an answer. A stop may have taken
    // that stream meanwhile, and one opened since is another turn's.
    public Task FailAsync(StreamKey stream, string conversationId, string told) =>
        InAgentOrderAsync(async () =>
        {
            var running = IsRunning(stream);
            if (running)
            {
                await WriteReplyAsync(new SendReplyParams
                {
                    ConversationId = conversationId, Content = told, ContentType = ReplyContentType.Error, IsComplete = true
                });
            }

            return running;
        });

    // A stop during vouching hands the send back, never sends it behind the cancel with no stream to answer on.
    // `send` answers whether the agent took it; on a no the place is still held, for its caller to release, as it
    // is where the topic stopped being shared with the sender meanwhile.
    public Task<SendStart> StartSendAsync(StreamKey opened, SenderSnapshot sender, TurnMessage turn, Func<bool> send) =>
        InAgentOrderAsync(() =>
        {
            var theirWords = turn.RerunOf is null && !turn.Continuation;
            lock (_streamLock)
            {
                var running = RunningOn(opened);
                if (running?.IsClosedTo(sender) == true)
                {
                    if (theirWords)
                    {
                        HandOver(QueuedMessage.Of(sender, turn, time.GetUtcNow()));
                    }

                    return Task.FromResult(SendStart.Unshared);
                }

                if (running is null)
                {
                    return Task.FromResult(
                        theirWords
                        && HandBackIfStopped(opened, QueuedMessage.Of(sender, turn, time.GetUtcNow())) == Queueing.Returned
                            ? SendStart.Returned
                            : SendStart.Dropped);
                }

                // Before it is sent: an answer in milliseconds could end the stream, and take the prompt with it, first.
                Prompted(sender.TopicId, turn.Continuation ? "" : turn.Content, sender.UserId, turn.Continuation ? null : turn.CorrelationId);
            }

            if (DrawnOnceSent(sender, turn, send))
            {
                return Task.FromResult(SendStart.Started);
            }

            lock (_streamLock)
            {
                Unprompted(sender.TopicId);
            }

            return Task.FromResult(SendStart.Unheard);
        });

    // One step for a writer: the message is drawn only once the agent has it, and before a word of its reply.
    // Continue's ask is nobody's message to draw.
    private bool DrawnOnceSent(SenderSnapshot sender, TurnMessage turn, Func<bool> send)
    {
        lock (_writeLock)
        {
            if (!send())
            {
                return false;
            }

            if (!turn.Continuation)
            {
                Write(sender.TopicId, PersonTurns.MessageOf(sender, turn, time.GetUtcNow()));
            }

            return true;
        }
    }

    private bool Start(QueuedTurn turn)
    {
        lock (_streamLock)
        {
            if (RunningOn(turn.Stream) is not { } running || running.Dispatching.RemoveAll(m => m.Id == turn.Message.Id) == 0)
            {
                return false;
            }

            running.Runs(turn.Message.Sender.Principal.Account!);
            _queueRevision++;
            return true;
        }
    }
}
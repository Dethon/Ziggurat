using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

// A turn's end or a place given up: the steers, the queue's head, or the stream's end and its push.
public sealed partial class StreamService
{
    private void CompleteStream(string topicId, bool startsSteers, string? endedBy = null)
    {
        EndedStream? ended;
        lock (_streamLock)
        {
            ended = GiveUpPlace(topicId, startsSteers, endedBy);
        }

        Announce(ended);
    }

    // The next waiting turn starts on the same stream; it ends only once nothing is pending or queued.
    // Under _streamLock, in the same step as whatever gave the place up, so a stop in between can neither
    // lose a message nor end another stream. Answers the ended stream to Announce, if it ended.
    private EndedStream? GiveUpPlace(string topicId, bool startsSteers, string? endedBy = null)
    {
        var running = RunningOf(topicId);
        return GoOn(topicId, running, running?.RemovePending() ?? 0, startsSteers, endedBy);
    }

    // `remaining` still pending: the steers waiting, else the queue's head, else the stream's end.
    private EndedStream? GoOn(string topicId, RunningQueue? running, int remaining, bool startsSteers, string? endedBy)
    {
        if (startsSteers && running is not null)
        {
            remaining = StartSteers(topicId, running, remaining, endedBy);
        }

        if (remaining > 0)
        {
            return null;
        }

        if (running is not null && TakeHead(running) is { } head)
        {
            running.PendingOnlyTheHead();
            _currentPrompts[topicId] = head.Message.Message.Content;
            _currentSenderIds[topicId] = head.Message.Sender.UserId;
            _dispatches.Writer.TryWrite(head);
            return null;
        }

        sessionService.TryGetSession(topicId, out var session);

        // Taken before the cleanup drops the buffer; read outside the lock every topic's IsStreaming waits on.
        IReadOnlyList<ChatStreamMessage> carried = _streamBuffers.TryGetValue(topicId, out var buffer) ? buffer.GetAll() : [];

        if (_responseChannels.TryRemove(topicId, out var channel))
        {
            channel.Complete();
        }

        CleanupStreamState(topicId);
        return session is { SpaceSlug: { } spaceSlug }
            ? new EndedStream(session, topicId, spaceSlug, session.TopicName, carried)
            : null;
    }

    private void Announce(EndedStream? ended)
    {
        if (ended is not null)
        {
            _push.Send(ended.Session, ended.TopicId, ended.SpaceSlug, ended.TopicName, ended.Carried);
        }
    }

    private QueuedTurn? TakeHead(RunningQueue running)
    {
        if (running.Waiting.Count == 0)
        {
            return null;
        }

        var head = running.Waiting[0];
        running.Waiting.RemoveAt(0);
        running.RunningFor = null;
        running.Dispatching.Add(head);
        _queueRevision++;
        return new QueuedTurn(head, running.Stream);
    }
}
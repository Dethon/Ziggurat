using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

// Steers: taken out of the queue into the running turn, and drawn at its end (chat-queue.md, "Steering").
public sealed partial class StreamService
{
    // While the running turn is the sender's own: taken out of the queue to wait as pending ahead of it
    // until the turn ends (StartSteers); the caller sends it to the agent now.
    public Steering Steer(string topicId, string queuedId, Account by)
    {
        lock (_streamLock)
        {
            if (RefusalToTake(topicId, queuedId, by) is { } refusal)
            {
                return new SteerRefused(refusal);
            }

            var running = RunningOf(topicId)!;
            if (running.RunningFor != by)
            {
                return new SteerRefused(TopicRefusals.NotYourTurn);
            }

            var message = TakeOut(running, queuedId);
            running.Steers.Add(new WaitingSteer(message));
            _waitingSteerKeys[message.Id] = 0;
            running.AddPending();
            return new Steered(message);
        }
    }

    // A steer the agent could not be sent, back at the queue's head; false if a stop took it with the
    // stream. If the turn ended while it was being sent, its place is given up and the queue goes on.
    public bool Unsteer(string topicId, QueuedMessage steer)
    {
        EndedStream? ended = null;
        lock (_streamLock)
        {
            if (RunningOf(topicId) is not { } running || running.Steers.RemoveAll(s => s.Message.Id == steer.Id) == 0)
            {
                return false;
            }

            _waitingSteerKeys.TryRemove(steer.Id, out _);
            running.Waiting.Insert(0, steer);
            _queueRevision++;
            if (running.EndedUnheard is { } turn)
            {
                running.EndedUnheard = null;
                ended = GiveUpPlace(topicId, startsSteers: true, turn.Key);
            }
            else
            {
                running.RemovePending();
            }
        }

        Announce(ended);
        return true;
    }

    // From now on the turn's end draws it; if that end already came while it was being sent, drawn at once.
    public void SteerHeard(string topicId, QueuedMessage steer)
    {
        EndedStream? ended = null;
        lock (_streamLock)
        {
            if (RunningOf(topicId) is not { } running
                || running.Steers.FirstOrDefault(s => s.Message.Id == steer.Id) is not { } waiting)
            {
                return;
            }

            waiting.Heard = true;
            if (running.EndedUnheard is { } turn)
            {
                running.EndedUnheard = null;
                ended = GoOn(topicId, running, running.Pending, startsSteers: true, turn.Key);
            }
        }

        Announce(ended);
    }

    // The steers' messages are written now, in order, before any of their answer. Only heard (or already
    // answered) steers are drawn; an unheard one (the last) waits for SteerHeard or Unsteer, and if nothing
    // else was drawn nothing runs until then (EndedUnheard). Unanswered ones go in together under the first
    // key (ReceiptFor tells the agent); the others keep their pending place until each ends under its own
    // key. An already-answered steer (refused on arrival) is drawn with its answer. Answers what is still pending.
    private int StartSteers(string topicId, RunningQueue running, int remaining, string? endedBy)
    {
        List<string> together = [];
        while (remaining > 0 && running.Steers is [{ Heard: true } or { Answered: true }, ..])
        {
            var steer = running.Steers[0];
            running.Steers.RemoveAt(0);
            _waitingSteerKeys.TryRemove(steer.Message.Id, out _);
            _queueRevision++;
            QueueChanged(topicId);
            var sender = steer.Message.Sender;
            Write(topicId, PersonTurns.MessageOf(sender, steer.Message.Message, time.GetUtcNow()));
            steer.Held.ForEach(chunk => Write(topicId, chunk));
            _currentPrompts[topicId] = steer.Message.Message.Content;
            _currentSenderIds[topicId] = sender.UserId;
            if (!steer.Answered)
            {
                running.RunningFor = sender.Principal.Account!;
                together.Add(steer.Message.Id);
                continue;
            }

            if (together.Count == 0)
            {
                running.RunningFor = null;
            }

            remaining = running.RemovePending();
        }

        if (together.Count > 1)
        {
            running.DrawnTogether = new DrawnSteers(endedBy, together);
            together.Skip(1).ToList().ForEach(key => running.Joined.Add(key));
        }

        if (together.Count == 0 && remaining > 0 && running.Steers.Count > 0)
        {
            running.EndedUnheard = new EndedTurn(endedBy);
        }

        return remaining;
    }
}
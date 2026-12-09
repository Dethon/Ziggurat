using System.Threading.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Extensions;

namespace Domain.Monitor;

// The message pump: dispatches commands at once and queues admitted turns for the turn loop.
internal sealed partial class ConversationGroup
{
    private async Task DispatchCommandsAndQueueTurnsAsync(
        IAsyncEnumerable<(IChannelConnection Channel, ChannelMessage Message)> messages,
        ChannelWriter<AdmittedTurn> writer,
        CancellationToken pumpCt)
    {
        try
        {
            await foreach (var x in messages.IgnoreCancellation(pumpCt))
            {
                switch (ChatCommandParser.Parse(x.Message.Content))
                {
                    case ChatCommand.Clear:
                        await ClearThreadAsync();
                        break;
                    case ChatCommand.Cancel:
                        _stopped = true;
                        // Before the cancel, which ends the turn that may be one of them.
                        foreach (var key in x.Message.ReturnedTurnKeys ?? [])
                        {
                            _returnedTurnKeys[key] = 0;
                        }

                        if (x.Message.ReturnedTurnKeys is not null && _drawnBefore is null)
                        {
                            _drawnBefore = _admitted;
                            _stoppedOn = x.Channel.ChannelId;
                        }

                        CancelOwnContext();
                        break;
                    default:
                        // TryWrite, not WriteAsync with the pump token: on an unbounded channel it always
                        // lands, so a message read as teardown cancels the pump is still named by its drain.
                        if (await AdmitAsync(x) is { } admitted
                            && !await RefusedForAnotherHouseholdsConversationAsync(admitted))
                        {
                            // Before it is queued: once queued it may be the running turn, which it must not cut.
                            if (admitted.Message.Steer)
                            {
                                SteerRunningTurn(admitted);
                            }

                            writer.TryWrite(admitted with { Order = _admitted++ });
                        }
                        else if (x.Message is { Steer: true, TurnKey: not null })
                        {
                            writer.TryWrite(new AdmittedTurn(x.Channel, x.Message, null) { Refused = true });
                        }

                        break;
                }
            }

            writer.TryComplete();
        }
        catch (OperationCanceledException)
        {
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    // A steer cuts only a running turn acting for its own person, by verified account — their own turn or
    // a fire their delegation vouches for (user's decision, 2026-12-09): never another person's, nobody's
    // fire, the guest's or a worker's. Otherwise it is just the next turn.
    private void SteerRunningTurn(AdmittedTurn steer)
    {
        if (_running is { Person: { } person } running && steer.Person == person)
        {
            running.Steering.Steer();
        }
    }

    // Turn keys a channel's reply receipt names as handed back by a stop, recorded as a cancel's are.
    public void TurnsReturned(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            _returnedTurnKeys[key] = 0;
        }
    }

    // Steers a channel drew together at a turn's end, in steer order: they go in as one turn.
    public void SteeredTogether(IReadOnlyList<string> keys)
    {
        if (keys.Count < 2)
        {
            return;
        }

        foreach (var key in keys)
        {
            _steeredTogether[key] = keys;
        }
    }

    private bool IsReturned(AdmittedTurn x) => x.Message.TurnKey is { } key && _returnedTurnKeys.ContainsKey(key);

    // The other steers drawn together with this one, taken off the queue in arrival (= steer) order. The pump
    // may not have admitted one yet, so it is waited for; a refused one says so (Refused) rather than leave
    // the wait hanging. Taking stops at anything else. Answers the turn's messages, this one first.
    private async Task<List<AdmittedTurn>> SteeredWithAsync(AdmittedTurn first, ChannelReader<AdmittedTurn> pending)
    {
        List<AdmittedTurn> together = [first];
        if (!first.Message.Steer || first.Message.TurnKey is not { } key || !_steeredTogether.TryGetValue(key, out var keys))
        {
            return together;
        }

        keys.ToList().ForEach(k => _steeredTogether.TryRemove(k, out _));
        var awaited = keys.SkipWhile(k => k != key).Skip(1).ToHashSet();
        try
        {
            while (awaited.Count > 0
                   && await pending.WaitToReadAsync(_turnCt)
                   && pending.TryPeek(out var next)
                   && next.Message is { Steer: true, TurnKey: { } nextKey }
                   && awaited.Contains(nextKey)
                   && (next.Refused || next.Person == first.Person))
            {
                pending.TryRead(out _);
                awaited.Remove(nextKey);
                if (next.Refused)
                {
                    continue;
                }

                if (IsReturned(next))
                {
                    LogDroppedTurn(logger, next.Message);
                    continue;
                }

                together.Add(next);
            }
        }
        catch (OperationCanceledException) when (_turnCt.IsCancellationRequested)
        {
        }

        return together;
    }
}
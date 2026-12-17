using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Domain.DTOs;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents;

// One turn's reply with what is said beside it read into it (BesideReplyContent). A reply stands still
// while a call runs, and the call that runs a worker is the longest there is; it stands still again while
// the conversation is summarised between two rounds. What happens meanwhile is said here (Say, which the
// turn's options carry to whoever has it to say) and read between the reply's own updates, so it reaches
// whoever reads the reply as it happens: a worker's steps always before their call's answer.
//
// The reply is read by this reader alone and one update at a time, as it was read without it: nothing
// runs ahead of whoever is reading, and a reply that fails fails with what it threw.
internal sealed class BesideReply
{
    private readonly Channel<AgentResponseUpdate> _said =
        Channel.CreateUnbounded<AgentResponseUpdate>(new UnboundedChannelOptions { SingleReader = true });

    // From inside a call or a request, on whatever thread that runs: never waits, and says nothing once
    // the reply is over.
    public void Say(AgentResponseUpdate update) => _said.Writer.TryWrite(update);

    // No part of the reply: kept in its history, the model would read it as its own.
    public static bool IsBeside(AgentResponseUpdate update) => update.Contents is [BesideReplyContent];

    public async IAsyncEnumerable<AgentResponseUpdate> Read(
        Func<CancellationToken, IAsyncEnumerable<AgentResponseUpdate>> reply,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Stopped by its reader leaving as well as by the turn's own token: a reader that leaves while the
        // reply waits on a call cannot let go of it until that wait ends.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var updates = reply(stop.Token).GetAsyncEnumerator(stop.Token);
        Task<bool>? next = null;
        try
        {
            // A page folds what is said of a call that is still out under the message that made the call,
            // which it is still writing. Of one that answered, or that this reply did not make (a turn
            // carried on from another's round), it goes under the last message the reply wrote, and is
            // not said where it has written none: under no message a page would begin one of its own.
            Dictionary<string, string?> messageOf = [];
            HashSet<string> answered = [];
            string? lastWritten = null;
            Task<bool>? heard = null;
            next = updates.MoveNextAsync().AsTask();
            while (true)
            {
                heard ??= _said.Reader.WaitToReadAsync(CancellationToken.None).AsTask();
                await Task.WhenAny(next, heard);

                // Before the reply's own update: a worker has said everything it will by the time its
                // call answers.
                while (_said.Reader.TryRead(out var said))
                {
                    said.MessageId = said.Contents.OfType<BesideReplyContent>()
                        .Select(c => answered.Contains(c.CallId) ? null : messageOf.GetValueOrDefault(c.CallId))
                        .FirstOrDefault() ?? lastWritten;
                    if (said.MessageId is not null)
                    {
                        yield return said;
                    }
                }

                heard = heard.IsCompleted ? null : heard;
                if (!next.IsCompleted)
                {
                    continue;
                }

                if (!await next)
                {
                    yield break;
                }

                var update = updates.Current;
                foreach (var call in update.Contents.OfType<FunctionCallContent>())
                {
                    messageOf[call.CallId] = update.MessageId;
                }

                answered.UnionWith(update.Contents.OfType<FunctionResultContent>().Select(r => r.CallId));
                lastWritten = update.MessageId ?? lastWritten;

                yield return update;
                next = updates.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            _said.Writer.TryComplete();
            await stop.CancelAsync();
            if (next is { IsCompleted: false })
            {
                await next.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }

            await updates.DisposeAsync();
        }
    }
}
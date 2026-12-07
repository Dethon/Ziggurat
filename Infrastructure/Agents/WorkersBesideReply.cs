using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Domain.DTOs;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents;

// One turn's reply with what its workers say read into it. A reply stands still while a call runs, and
// the call that runs a worker is the longest there is: what the worker does meanwhile is said here (Say,
// which the turn's options carry to the call) and read between the reply's own updates, so it reaches
// whoever reads the reply as it happens and always before the call's answer.
//
// The reply is read by this reader alone and one update at a time, as it was read without it: nothing
// runs ahead of whoever is reading, and a reply that fails fails with what it threw.
internal sealed class WorkersBesideReply
{
    private readonly Channel<AgentResponseUpdate> _said =
        Channel.CreateUnbounded<AgentResponseUpdate>(new UnboundedChannelOptions { SingleReader = true });

    // From inside a call, on whatever thread the worker is read: never waits, and says nothing once the
    // reply is over.
    public void Say(AgentResponseUpdate update) => _said.Writer.TryWrite(update);

    public static bool IsWorkers(AgentResponseUpdate update) => update.Contents is [WorkerActivityContent];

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
            // A page folds a call's steps under the message that made the call.
            Dictionary<string, string?> messageOf = [];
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
                    said.MessageId = said.Contents.OfType<WorkerActivityContent>()
                        .Select(c => messageOf.GetValueOrDefault(c.CallId))
                        .FirstOrDefault();
                    yield return said;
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
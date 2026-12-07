using System.Runtime.CompilerServices;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Infrastructure.Agents;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents;

// A reply waits on the call that runs a worker, and what the worker does meanwhile is said in that reply.
public class WorkersBesideReplyTests
{
    private static AgentResponseUpdate Said(string callId, int at) =>
        new() { Contents = [new WorkerActivityContent(callId, [new WorkerStep(at, Reasoning: "looking")])] };

    [Fact]
    public async Task WhatAWorkerSays_IsReadWhileTheReplyWaitsOnItsCall_UnderTheCallsMessage()
    {
        var workers = new WorkersBesideReply();
        var calling = new TaskCompletionSource();
        var answered = new TaskCompletionSource();

        async IAsyncEnumerable<AgentResponseUpdate> reply([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new AgentResponseUpdate
            {
                MessageId = "m1", Contents = [new FunctionCallContent("c1", "run_subagent", new Dictionary<string, object?>())]
            };
            calling.SetResult();
            await answered.Task.WaitAsync(ct);
            yield return new AgentResponseUpdate { MessageId = "t1", Contents = [new FunctionResultContent("c1", "done")] };
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var reading = workers.Read(reply, cts.Token).GetAsyncEnumerator(cts.Token);

        (await reading.MoveNextAsync()).ShouldBeTrue();
        var next = reading.MoveNextAsync();
        await calling.Task.WaitAsync(cts.Token);
        workers.Say(Said("c1", 0));

        // Read with the call still unanswered: the reply's own next update is not what it waits for.
        (await next).ShouldBeTrue();
        reading.Current.Contents.ShouldHaveSingleItem().ShouldBeOfType<WorkerActivityContent>();
        reading.Current.MessageId.ShouldBe("m1");

        workers.Say(Said("c1", 1));
        answered.SetResult();
        (await reading.MoveNextAsync()).ShouldBeTrue();
        reading.Current.Contents.ShouldHaveSingleItem().ShouldBeOfType<WorkerActivityContent>();
        (await reading.MoveNextAsync()).ShouldBeTrue();
        reading.Current.Contents.ShouldHaveSingleItem().ShouldBeOfType<FunctionResultContent>();
        (await reading.MoveNextAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task AReplyThatFails_FailsAsItDid()
    {
        var workers = new WorkersBesideReply();

        async IAsyncEnumerable<AgentResponseUpdate> reply([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new AgentResponseUpdate { MessageId = "m1", Contents = [new TextContent("so far")] };
            await Task.Yield();
            throw new InvalidDataException("the wire broke");
        }

        var read = new List<AgentResponseUpdate>();
        var failure = await Should.ThrowAsync<InvalidDataException>(async () =>
        {
            await foreach (var update in workers.Read(reply, CancellationToken.None))
            {
                read.Add(update);
            }
        });

        failure.Message.ShouldBe("the wire broke");
        read.ShouldHaveSingleItem();
    }

    // Whoever reads the reply may stop reading it with a worker still running: the reply is then stopped,
    // not left running with nobody to hear it.
    [Fact]
    public async Task AReplyNobodyReadsAnyMore_IsStopped()
    {
        var workers = new WorkersBesideReply();
        var stopped = new TaskCompletionSource();

        async IAsyncEnumerable<AgentResponseUpdate> reply([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new AgentResponseUpdate { MessageId = "m1", Contents = [new TextContent("so far")] };
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                stopped.SetResult();
            }
        }

        await foreach (var update in workers.Read(reply, CancellationToken.None))
        {
            if (update.Contents is [WorkerActivityContent])
            {
                break;
            }

            workers.Say(Said("c1", 0));
        }

        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
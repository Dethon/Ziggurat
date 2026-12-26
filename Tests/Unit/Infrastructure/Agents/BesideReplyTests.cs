using System.Runtime.CompilerServices;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Infrastructure.Agents;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents;

// A reply waits on the call that runs a worker, and what the worker does meanwhile is said in that reply.
public class BesideReplyTests
{
    private static AgentResponseUpdate Said(string callId, int at) =>
        new() { Contents = [new WorkerActivityContent(callId, [new WorkerStep(at, Reasoning: "looking")])] };

    [Fact]
    public async Task WhatAWorkerSays_IsReadWhileTheReplyWaitsOnItsCall_UnderTheCallsMessage()
    {
        var workers = new BesideReply();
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
        var workers = new BesideReply();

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
        var workers = new BesideReply();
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

    // A summary is written between two rounds, with every call of the last one answered: it is said
    // under the message the reply last wrote, the one that holds those answers and that a page is still
    // writing, and is no more the reply's own than a worker's steps are.
    [Fact]
    public async Task ThatTheConversationWasSummarised_IsSaidUnderTheLastMessageTheReplyWrote()
    {
        var beside = new BesideReply();

        async IAsyncEnumerable<AgentResponseUpdate> reply([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new AgentResponseUpdate { MessageId = "m1", Contents = [new FunctionCallContent("c1", "look", new Dictionary<string, object?>())] };
            yield return new AgentResponseUpdate { MessageId = "t1", Contents = [new FunctionResultContent("c1", "seen")] };
            beside.Say(new AgentResponseUpdate { Contents = [new ConversationCompactedContent("c1", new CompactionMark(900, 120))] });
            await Task.Yield();
            yield return new AgentResponseUpdate { MessageId = "m2", Contents = [new TextContent("carrying on")] };
        }

        var read = await beside.Read(reply, CancellationToken.None).ToListAsync();

        read.Select(u => u.MessageId).ShouldBe(["m1", "t1", "t1", "m2"]);
        IsBeside(read[2]).ShouldBeTrue();
        read.Count(IsBeside).ShouldBe(1);
    }

    // A turn carried on from another's round names a call this reply never made: said under the last
    // message it wrote, and not at all where it has written none, since a page would begin a message
    // of its own for a step under no id it knows.
    [Fact]
    public async Task WhatIsSaidOfACallTheReplyDidNotMake_GoesUnderItsLastMessage_OrIsNotSaid()
    {
        var beside = new BesideReply();

        async IAsyncEnumerable<AgentResponseUpdate> reply([EnumeratorCancellation] CancellationToken ct)
        {
            beside.Say(new AgentResponseUpdate { Contents = [new ConversationCompactedContent("earlier", new CompactionMark(900))] });
            await Task.Yield();
            yield return new AgentResponseUpdate { MessageId = "m1", Contents = [new TextContent("carrying on")] };
            beside.Say(new AgentResponseUpdate { Contents = [new ConversationCompactedContent("earlier", new CompactionMark(900, 120))] });
            await Task.Yield();
            yield return new AgentResponseUpdate { MessageId = "m2", Contents = [new TextContent("done")] };
        }

        var read = await beside.Read(reply, CancellationToken.None).ToListAsync();

        read.Select(u => u.MessageId).ShouldBe(["m1", "m1", "m2"]);
        read.Where(IsBeside).ShouldHaveSingleItem().Contents.OfType<ConversationCompactedContent>()
            .ShouldHaveSingleItem().Mark.ShouldBe(new CompactionMark(900, 120));
    }

    private static bool IsBeside(AgentResponseUpdate update) => update.Contents is [BesideReplyContent];
}
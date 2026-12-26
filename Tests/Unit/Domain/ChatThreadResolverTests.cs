using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain;

public class ChatThreadResolverTests
{
    // What a sandbox keeps of a conversation is in use while anything of it runs here, and a group
    // that was stopped is still running until it has ended: its command is being killed, not gone.
    [Fact]
    public async Task IsLive_FromTheGroupsStart_UntilAStoppedGroupHasEnded_AndSaysSoThen()
    {
        var resolver = new ChatThreadResolver();
        var key = new AgentKey("7:42");
        var conversation = new ConversationRef("jonas", "7:42");
        var ended = new TaskCompletionSource<AgentKey>(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.Ended += ended.SetResult;
        var before = resolver.IsLive(conversation);
        var context = resolver.Resolve(key);

        var running = resolver.IsLive(conversation);
        resolver.Cancel(key, context);
        var ending = resolver.IsLive(conversation);
        context.End();

        (await ended.Task.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe(key);
        (before, running, ending, resolver.IsLive(conversation)).ShouldBe((false, true, true, false));
    }

    // A fire works in the workspace its schedule was written in, which is another conversation's:
    // that one is in use for as long as the fire's group lives, whatever became of it meanwhile.
    [Fact]
    public async Task IsLive_ForTheWorkspaceAFireWorksIn_UntilTheFiresGroupHasEnded()
    {
        var resolver = new ChatThreadResolver();
        var fire = new AgentKey("sched-9-1", "jonas");
        var writers = new ConversationRef("jonas", "7:42");
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.Ended += _ => ended.SetResult();
        var context = resolver.Resolve(fire);

        resolver.WorkingIn(fire, writers);
        var atWork = resolver.IsLive(writers);
        resolver.Cancel(fire, context);
        var stopping = resolver.IsLive(writers);
        context.End();
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(30));

        (atWork, stopping, resolver.IsLive(writers)).ShouldBe((true, true, false));
    }

    [Fact]
    public void Resolve_HandlesKeyIdentityCorrectly()
    {
        var resolver = new ChatThreadResolver();
        var key1 = new AgentKey("1:1");
        var key2 = new AgentKey("2:2");

        var context1 = resolver.Resolve(key1);
        context1.ShouldNotBeNull();

        var context1Again = resolver.Resolve(key1);
        context1Again.ShouldBeSameAs(context1);

        var context2 = resolver.Resolve(key2);
        context2.ShouldNotBeSameAs(context1);
    }

    [Fact]
    public async Task CleanAsync_WithExistingKey_RemovesKeyAndCompletesContext()
    {
        // Arrange
        var resolver = new ChatThreadResolver();
        var key = new AgentKey("1:1");
        var context = resolver.Resolve(key);

        // Act
        await resolver.ClearAsync(key);

        // Assert
        resolver.AgentKeys.ShouldNotContain(key);
        context.Cts.IsCancellationRequested.ShouldBeTrue();
    }

    [Fact]
    public void Cancel_WhenAFreshContextReplacedTheCallersOne_LeavesTheReplacementAlone()
    {
        // The dying group asks to cancel the context it resolved, not "whatever is under this
        // key now". A group torn down by a /cancel can still be inside its establish path, and
        // by the time it fails the next message has opened a fresh group with a fresh context.
        // Disposing that one would kill the successor's turn and drop the user's new message.
        var resolver = new ChatThreadResolver();
        var key = new AgentKey("1:1");
        var first = resolver.Resolve(key);
        resolver.Cancel(key, first);
        var second = resolver.Resolve(key);

        resolver.Cancel(key, first);

        second.Cts.IsCancellationRequested.ShouldBeFalse();
        resolver.AgentKeys.ShouldContain(key);
    }

    [Fact]
    public async Task ClearAsync_WithNoLiveContext_StillClearsPersistedState()
    {
        // A /clear on a conversation with no live group — routine after a restart — wipes the
        // persisted thread too; the delete is a single idempotent key delete.
        var stateStore = new Mock<IThreadStateStore>();
        stateStore.Setup(s => s.ClearAsync(It.IsAny<AgentKey>())).Returns(Task.CompletedTask);
        var resolver = new ChatThreadResolver(stateStore.Object);
        var key = new AgentKey("1:1");

        await resolver.ClearAsync(key);

        stateStore.Verify(s => s.ClearAsync(key), Times.Once);
    }

    // A context let go of by a stop or a clear may still have its group tearing down; the next one resolved
    // under the key carries that group's end as its predecessor, until it ended.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolve_AfterTheKeysContextWasLetGo_WaitsForThatGroupsEnd_UntilItEnded(bool cleared)
    {
        var resolver = new ChatThreadResolver();
        var key = new AgentKey("1:1");
        var first = resolver.Resolve(key);
        if (cleared)
        {
            await resolver.ClearAsync(key);
        }
        else
        {
            resolver.Cancel(key, first);
        }

        var next = resolver.Resolve(key);
        next.Predecessor.ShouldBe(first);

        first.End();
        await Eventually.Until(
            () =>
            {
                var after = resolver.Resolve(new AgentKey("1:1"));
                resolver.Cancel(key, after);
                after.End();
                return after.Predecessor is null;
            },
            "the ended group to be forgotten");
    }

    // A clear is told to every group of the conversation still at work: the one it stops, and one a stop let go
    // of before it that is still tearing down, whether or not another took its place meanwhile.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearAsync_IsToldToTheGroupItStops_AndToThoseStillEnding(bool followed)
    {
        var resolver = new ChatThreadResolver();
        var key = new AgentKey("1:1");
        var stopped = resolver.Resolve(key);
        resolver.Cancel(key, stopped);
        var live = followed ? resolver.Resolve(key) : null;

        await resolver.ClearAsync(key);

        stopped.IsCleared.ShouldBeTrue();
        (live?.IsCleared ?? true).ShouldBeTrue();
        resolver.Resolve(key).IsCleared.ShouldBeFalse();
    }
}
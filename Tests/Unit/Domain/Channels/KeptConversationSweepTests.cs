using Domain.Agents;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Channels;

// A workspace removed is gone for good, so the sweep names a conversation only on proof.
public class KeptConversationSweepTests
{
    private static readonly ConversationRef _alive = new("jonas", "7:1");
    private static readonly ConversationRef _deleted = new("jonas", "7:2");
    private static readonly IReadOnlySet<string> _agents = new HashSet<string> { "jonas" };

    private readonly Mock<IThreadStateStore> _store = new();
    private readonly HashSet<ConversationRef> _running = [];
    private int _asked;

    public KeptConversationSweepTests() => Knows(_alive);

    private void Knows(ConversationRef conversation) =>
        _store.Setup(s => s.IsKnownAsync(new AgentKey(conversation.ConversationId, conversation.AgentId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

    private Task<IReadOnlyList<ConversationRef>> GoneAsync(
        IReadOnlyList<ConversationRef> kept, IReadOnlyList<ConversationRef>? named = null, bool unasked = false, bool recoverable = false) =>
        new KeptConversationSweep(_store.Object, _running.Contains, NullLogger.Instance).GoneAsync(
            kept, recoverable, _agents,
            _ =>
            {
                _asked++;
                return Task.FromResult(unasked ? null : named ?? []);
            },
            CancellationToken.None);

    [Fact]
    public async Task AConversationTheStoreNoLongerKnows_IsGone_AndOneItKnowsIsNot() =>
        (await GoneAsync([_alive, _deleted])).ShouldBe([_deleted]);

    // Most sweeps find nothing gone, and then no server that keeps delegations is asked anything.
    [Fact]
    public async Task WithNothingGone_NoDelegationIsAskedFor()
    {
        (await GoneAsync([_alive])).ShouldBeEmpty();

        _asked.ShouldBe(0);
    }

    // A first turn that has run long enough for its mark in the store to lapse has still written no
    // history: removing its workspace would kill the command it is running.
    [Fact]
    public async Task AConversationWithATurnRunningHere_IsNotGone()
    {
        _running.Add(_deleted);

        (await GoneAsync([_alive, _deleted])).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkspaceADelegationNames_IsItsFires_ThoughItsConversationIsGone() =>
        (await GoneAsync([_alive, _deleted, new("jonas", "7:3")], named: [_deleted]))
            .ShouldBe([new ConversationRef("jonas", "7:3")]);

    // Unreachable is not "keeps none": the schedule whose workspace this is may be on that server.
    [Fact]
    public async Task WhereTheDelegationsCouldNotBeAsked_NothingIsGone() =>
        (await GoneAsync([_alive, _deleted], unasked: true)).ShouldBeEmpty();

    [Fact]
    public async Task AnotherHostsAgentsConversation_IsNotThisHostsToAnswerFor() =>
        (await GoneAsync([_alive, _deleted, new("somebody-elses", "7:9")])).ShouldBe([_deleted]);

    [Fact]
    public async Task TheWorkspaceABuiltAppsPagesShare_IsNoConversations_AndStays() =>
        (await GoneAsync([_alive, _deleted, new("jonas", ConversationContext.NoConversation)])).ShouldBe([_deleted]);

    // A store flushed or restored empty knows no conversation; every workspace would go with it.
    [Fact]
    public async Task WhereNothingKeptIsKnown_TheStoreIsDoubted_AndNothingIsGone() =>
        (await GoneAsync([_deleted, new("jonas", "7:3")])).ShouldBeEmpty();

    // Where a removal loses nothing the store need not be doubted: the one thing kept is often a deleted conversation's.
    [Fact]
    public async Task WhereWhatIsKeptOutlivesItsRemoval_TheOnlyOneKeptMayBeGone()
    {
        (await GoneAsync([_deleted], recoverable: true)).ShouldBe([_deleted]);
        (await GoneAsync([_deleted], named: [_deleted], recoverable: true)).ShouldBeEmpty();
        (await GoneAsync([_deleted], unasked: true, recoverable: true)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AStoreThatCannotAnswer_FailsTheSweep_RatherThanReadingAsGone()
    {
        _store.Setup(s => s.IsKnownAsync(It.IsAny<AgentKey>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("redis"));

        await Should.ThrowAsync<TimeoutException>(() => GoneAsync([_alive, _deleted]));
    }
}
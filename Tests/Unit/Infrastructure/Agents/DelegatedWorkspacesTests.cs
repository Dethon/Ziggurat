using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Security;
using Infrastructure.Agents.Mcp;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents;

// A workspace a schedule or a watch names is kept, so "which are named" is answered only when
// every server that could keep one for the household was asked.
public class DelegatedWorkspacesTests
{
    private const string Home = "t-home";
    private static readonly ConversationRef _one = new("jonas", "7:1");
    private static readonly ConversationRef _two = new("jonas", "7:2");

    private static IChannelConnection Channel(string id, ChannelHousehold household, IReadOnlyList<ConversationRef>? named)
    {
        var channel = new Mock<IChannelConnection>();
        channel.SetupGet(c => c.ChannelId).Returns(id);
        channel.SetupGet(c => c.Household).Returns(household);
        channel.As<IKeepsDelegations>().Setup(k => k.KeptAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(named?.Select(Watch).ToList());
        return channel.Object;
    }

    private static StoredDelegation Watch(ConversationRef workspace) =>
        new(DelegatedObject.Watch, "w", TestDelegations.For(
            new Account(Home, "u-ana"), ChannelIds.SignalR, new DelegatedObject(DelegatedObject.Watch, "w", "{}"), workspace), "{}", null, "jonas");

    private static DelegatedWorkspaces Over(
        IReadOnlyList<IChannelConnection> channels, IReadOnlyList<string>? holdingHomeAssistant = null, Exception? accountsDown = null) =>
        new(ConnectionSet.Of(channels), [new OwnChannelServer("homeassistant", "homeassistant")],
            (_, _) => accountsDown is null ? Task.FromResult(holdingHomeAssistant ?? []) : Task.FromException<IReadOnlyList<string>>(accountsDown));

    [Fact]
    public async Task TheDeploymentsServersAndTheHouseholdsOwn_AreAsked_AndAnotherHouseholdsIsNot()
    {
        var named = await Over(
        [
            Channel("scheduling", ChannelHousehold.Every, [_one]),
            Channel("homeassistant", ChannelHousehold.Own(Home, true), [_two, _one]),
            Channel("homeassistant", ChannelHousehold.Own("t-other", false), null)
        ]).OfAsync(Home, CancellationToken.None);

        named.ShouldBe([_one, _two]);
    }

    [Fact]
    public async Task AServerThatCouldNotBeAsked_LeavesTheAnswerUnknown() =>
        (await Over([Channel("scheduling", ChannelHousehold.Every, [_one]), Channel("sugary", ChannelHousehold.Every, null)])
            .OfAsync(Home, CancellationToken.None)).ShouldBeNull();

    // Its watches are on a server that has not connected since the agent started: there is no
    // connection to ask, and the household holding a credential for it is how that is known.
    [Fact]
    public async Task AHouseholdsOwnServerThatHasNeverConnected_LeavesTheAnswerUnknown() =>
        (await Over([Channel("scheduling", ChannelHousehold.Every, [])], holdingHomeAssistant: [Home])
            .OfAsync(Home, CancellationToken.None)).ShouldBeNull();

    [Fact]
    public async Task AHouseholdHoldingNoSuchServer_HasNothingThereToAsk() =>
        (await Over([Channel("scheduling", ChannelHousehold.Every, [_one])], holdingHomeAssistant: ["t-other"])
            .OfAsync(Home, CancellationToken.None)).ShouldBe([_one]);

    [Fact]
    public async Task WhereNobodyCanSayWhoHoldsAServer_TheAnswerIsUnknown() =>
        (await Over([Channel("scheduling", ChannelHousehold.Every, [])], accountsDown: AccountsAway.Failure())
            .OfAsync(Home, CancellationToken.None)).ShouldBeNull();
}
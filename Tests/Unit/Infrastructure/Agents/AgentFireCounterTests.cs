using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Security;
using Infrastructure.Agents.Mcp;
using Moq;
using Shouldly;

namespace Tests.Unit.Infrastructure.Agents;

// What still fires at an agent its owner asks to remove, counted off the server that keeps it: this
// household's alone, and never "none" from an answer that does not say.
public class AgentFireCounterTests
{
    private const string Casa = "t-casa";
    private const string Otra = "t-otra";

    private static IChannelConnection Channel(string id, ChannelHousehold household, IReadOnlyList<StoredDelegation>? kept)
    {
        var channel = new Mock<IChannelConnection>();
        channel.SetupGet(c => c.ChannelId).Returns(id);
        channel.SetupGet(c => c.Household).Returns(household);
        channel.As<IKeepsDelegations>().Setup(k => k.KeptAsync(It.IsAny<CancellationToken>())).ReturnsAsync(kept);
        return channel.Object;
    }

    private static StoredDelegation Watch(string id, string? agentId, string? household = null) =>
        new(DelegatedObject.Watch, id, null, "{}", null, agentId, household);

    private static Task<int?> CountAsync(string channelId, params IChannelConnection[] channels) =>
        new AgentFireCounter(ConnectionSet.Of(channels)).CountAsync(Casa, channelId, "chef", CancellationToken.None);

    // The deployment's server keeps every household's, and two households may each have an agent of one id.
    [Fact]
    public async Task OnADeploymentsServer_OnlyThisHouseholdsObjects_AtThisAgent_AreCounted() =>
        (await CountAsync("sugary", Channel("sugary", ChannelHousehold.Every,
        [
            Watch("low", "chef", Casa), Watch("high", "chef", Casa), Watch("other", "jonas", Casa), Watch("theirs", "chef", Otra)
        ]))).ShouldBe(2);

    // Whose a home's watches are is whose server it is, never what the server says of them.
    [Fact]
    public async Task OnAHouseholdsOwnServer_ItsWatchesAreItsHouseholds_AndAnothersIsNeverAsked() =>
        (await CountAsync("homeassistant",
            Channel("homeassistant", ChannelHousehold.Own(Otra, false), [Watch("a", "chef"), Watch("b", "chef", Casa)]),
            Channel("homeassistant", ChannelHousehold.Own(Casa, false), [Watch("washer", "chef"), Watch("door", "jonas")])))
        .ShouldBe(1);

    // Fired once and kept until somebody clears it away, it needs no agent.
    [Fact]
    public async Task ASpentOneShot_IsNotCounted() =>
        (await CountAsync("sugary", Channel("sugary", ChannelHousehold.Every,
            [Watch("low", "chef", Casa), Watch("tonight", "chef", Casa) with { Spent = true }]))).ShouldBe(1);

    [Fact]
    public async Task AServerThatKeepsNothingOfTheirs_CountsNone() =>
        (await CountAsync("sugary", Channel("sugary", ChannelHousehold.Every, [Watch("theirs", "chef", Otra)]))).ShouldBe(0);

    [Fact]
    public async Task AServerThatCouldNotBeAsked_LeavesTheCountUnknown() =>
        (await CountAsync("sugary", Channel("sugary", ChannelHousehold.Every, null))).ShouldBeNull();

    // A household's own server that has not connected since the agent started has no connection to ask;
    // another household's of the same name is not it.
    [Fact]
    public async Task AServerWithNoConnection_LeavesTheCountUnknown() =>
        (await CountAsync("homeassistant", Channel("homeassistant", ChannelHousehold.Own(Otra, false), []))).ShouldBeNull();

    [Fact]
    public async Task AnObjectNamingNoAgent_LeavesTheCountUnknown() =>
        (await CountAsync("homeassistant", Channel("homeassistant", ChannelHousehold.Own(Casa, false),
            [Watch("washer", "jonas"), Watch("door", null)]))).ShouldBeNull();

    // It may be this household's; another's that names no agent is not.
    [Fact]
    public async Task OnADeploymentsServer_AnObjectNamingNoHousehold_LeavesTheCountUnknown()
    {
        (await CountAsync("sugary", Channel("sugary", ChannelHousehold.Every, [Watch("low", "chef", Casa), Watch("whose", "jonas")])))
            .ShouldBeNull();
        (await CountAsync("sugary", Channel("sugary", ChannelHousehold.Every, [Watch("low", "chef", Casa), Watch("theirs", null, Otra)])))
            .ShouldBe(1);
    }
}
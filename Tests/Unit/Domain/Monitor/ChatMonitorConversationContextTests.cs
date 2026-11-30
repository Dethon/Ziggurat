using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Monitor;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Tests.Unit.Domain;

namespace Tests.Unit.Domain.Monitor;

public class ChatMonitorConversationContextTests
{
    [Fact]
    public async Task Monitor_InteractiveMessage_StampsOriginContextOnUserMessage()
    {
        var threadResolver = MonitorTestMocks.CreateThreadResolver();
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "conv-1", channelId: "signalr", agentId: "jonas", sender: "test");
        var signalr = MonitorTestMocks.CreateChannel("signalr", message);
        var fakeAgent = MonitorTestMocks.CreateAgent();

        var monitor = new ChatMonitor(
            [signalr],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            new Mock<ILogger<ChatMonitor>>().Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        fakeAgent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        var userMessage = messages!.ShouldHaveSingleItem();
        var context = userMessage.GetConversationContext().ShouldNotBeNull();
        context.AgentId.ShouldBe("jonas");
        context.ConversationId.ShouldBe("conv-1");
        context.UserId.ShouldBe("test");
        context.Origin.ShouldBe(new ReplyTarget("signalr", "conv-1"));
    }

    [Fact]
    public void BuildConversationContext_UsesFirstDeliveryTarget()
    {
        var channel = new FakeChannelConnection { ChannelId = "telegram" };
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "fire-1", channelId: "scheduling", agentId: "jonas");
        var targets = new[] { new DeliveryTarget(channel, "t-9") };

        var context = DeliveryTargetResolver.BuildConversationContext(message, targets);

        context.ConversationId.ShouldBe("t-9");
        context.Origin.ShouldBe(new ReplyTarget("telegram", "t-9"));
    }

    // What the turn asked for rides to every server the turn calls, so a host that would ask a
    // hosted judge can see the turn was addressed to the local box.
    [Fact]
    public void BuildConversationContext_CarriesTheModelTheTurnAskedFor()
    {
        var message = MonitorTestMocks.CreateChannelMessage() with
        {
            ConfigPatch = new AgentConfigPatch { Model = "lemonade/qwen3" }
        };

        DeliveryTargetResolver.BuildConversationContext(message, []).ConfigPatchModel.ShouldBe("lemonade/qwen3");
        DeliveryTargetResolver.BuildConversationContext(MonitorTestMocks.CreateChannelMessage(), [])
            .ConfigPatchModel.ShouldBeNull();
    }

    // A background script's ask changes nothing, and says so to whoever acts on its calls; every other turn,
    // a page's ask among them, does not, and then says nothing of it on the wire.
    [Fact]
    public void BuildConversationContext_SaysABackgroundAskChangesNothing_AndOfNoOtherTurn()
    {
        var ask = MonitorTestMocks.CreateChannelMessage() with { AppTurn = new AppTurn { AppId = "app", Instructions = "Answer." } };

        var background = DeliveryTargetResolver.BuildConversationContext(
            ask with { AppTurn = ask.AppTurn with { Background = true } }, []);
        background.ChangesNothing.ShouldBeTrue();
        JsonSerializer.Deserialize<ConversationContext>(JsonSerializer.Serialize(background)).ShouldNotBeNull().ChangesNothing.ShouldBeTrue();

        DeliveryTargetResolver.BuildConversationContext(ask, []).ChangesNothing.ShouldBeFalse();
        var ordinary = DeliveryTargetResolver.BuildConversationContext(MonitorTestMocks.CreateChannelMessage(), []);
        ordinary.ChangesNothing.ShouldBeFalse();
        JsonSerializer.Serialize(ordinary).ShouldNotContain("ChangesNothing", Case.Insensitive);
    }

    [Fact]
    public void BuildConversationContext_NoTargets_FallsBackToMessageOrigin()
    {
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "conv-2", channelId: "voice", agentId: "jonas") with
        { SatelliteId = "fran-office-01" };

        var context = DeliveryTargetResolver.BuildConversationContext(message, []);

        context.ConversationId.ShouldBe("conv-2");
        context.Origin.ShouldBe(new ReplyTarget("voice", "conv-2", "fran-office-01"));
    }

    // An unprompted fire is on behalf of the person its author named: the watch's or the schedule's
    // `userId` is the user the agent runs as, not the sender label the channel stamps on the fire.
    [Fact]
    public void BuildConversationContext_PrefersTheFiresUserIdOverItsSender()
    {
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "watch-1", channelId: "homeassistant", agentId: "jonas") with
        { Sender = "watch", UserId = "fran" };

        var context = DeliveryTargetResolver.BuildConversationContext(message, []);

        context.UserId.ShouldBe("fran");
    }

    [Fact]
    public void BuildConversationContext_WithoutAUserId_TheSenderIsTheUser()
    {
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "conv-1", channelId: "signalr", agentId: "jonas") with
        { Sender = "test", UserId = null };

        var context = DeliveryTargetResolver.BuildConversationContext(message, []);

        context.UserId.ShouldBe("test");
    }

    // A person's own message is vouched for by the channel it arrived on, whatever reply target the
    // turn resolves to.
    [Fact]
    public void BuildConversationContext_APersonsOwnMessage_IsVouchedForByTheChannelItArrivedOn()
    {
        var channel = new FakeChannelConnection { ChannelId = "signalr" };
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "c-1", channelId: "telegram", agentId: "jonas") with
        { Sender = "FranTG", UserId = null };

        var context = DeliveryTargetResolver.BuildConversationContext(message, [new DeliveryTarget(channel, "w-1")]);

        context.Principal.ShouldBe(new Principal("telegram", "FranTG"));
    }

    // A channel that knows the person's account stamps it on their own message, and the turn acts
    // for that account rather than for the sender label the channel shows.
    [Fact]
    public void BuildConversationContext_APersonsStampedPrincipal_KeepsItsAccount()
    {
        var stamped = new Principal("signalr", "u-1", new Account("t-1", "u-1"));
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "7:42", channelId: "signalr", agentId: "jonas") with
        { Sender = "Fran", UserId = null, Principal = stamped };

        var context = DeliveryTargetResolver.BuildConversationContext(message, []);

        context.Principal.ShouldBe(stamped);
    }

    // A fire's principal is the one its server stamped from the turn that set it going; its
    // userId and its delivery channel are no evidence of who that was.
    [Fact]
    public void BuildConversationContext_AFire_CarriesOnlyTheStampedPrincipal()
    {
        var stamped = MonitorTestMocks.CreateChannelMessage(
            conversationId: "fire-1", channelId: "scheduling", agentId: "jonas") with
        {
            Sender = "scheduler",
            UserId = "fran",
            Origin = new MessageOrigin(MessageOriginKind.Schedule, "s-1"),
            Principal = new Principal("telegram", "FranTG")
        };
        var unstamped = stamped with { Principal = null };

        DeliveryTargetResolver.BuildConversationContext(stamped, []).Principal
            .ShouldBe(new Principal("telegram", "FranTG"));
        DeliveryTargetResolver.BuildConversationContext(unstamped, []).Principal.ShouldBeNull();
    }

    // A server answering one of the turn's calls can tell a fire from a person: the handoff tool
    // refuses to mint a login link on a turn nobody is present for.
    [Theory]
    [InlineData(MessageOriginKind.Schedule)]
    [InlineData(MessageOriginKind.Watch)]
    public void BuildConversationContext_AFire_CarriesItsOriginKind(MessageOriginKind kind)
    {
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "fire-1", channelId: "scheduling", agentId: "jonas") with
        { Origin = new MessageOrigin(kind, "s-1") };

        DeliveryTargetResolver.BuildConversationContext(message, []).OriginKind.ShouldBe(kind);
    }

    [Fact]
    public void BuildConversationContext_APersonsMessage_CarriesNoOriginKind()
    {
        var message = MonitorTestMocks.CreateChannelMessage(
            conversationId: "conv-1", channelId: "signalr", agentId: "jonas");

        DeliveryTargetResolver.BuildConversationContext(message, []).OriginKind.ShouldBeNull();
    }
}
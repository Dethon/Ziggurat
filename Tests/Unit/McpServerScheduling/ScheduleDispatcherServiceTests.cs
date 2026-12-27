using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Infrastructure.Validation;
using Mcp.Hosting;
using McpServerScheduling.Services;
using McpServerScheduling.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.Mcp.Hosting;
using Xunit;

namespace Tests.Unit.McpServerScheduling;

public class ScheduleDispatcherServiceTests
{
    [Fact]
    public async Task DispatchDueAsync_RecurringSchedule_RecomputesNextRunInLocalZone()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test-plus2", TimeSpan.FromHours(2), "p2", "p2");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(zone);
        var store = StoreWithDue(Recurring());
        var emitter = Probe(delivers: true);

        await BuildDispatcher(store.Object, emitter, new CronValidator(), clock).DispatchDueAsync(CancellationToken.None);

        // "0 8 * * *" at 08:00 local (+02:00) = 06:00 UTC; now is 00:00Z so next occurrence is same day
        store.Verify(
            s => s.UpdateLastRunAsync(
                "home", "daily", It.IsAny<DateTime>(), new DateTime(2026, 7, 1, 6, 0, 0, DateTimeKind.Utc), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // Kept from before such a cron was refused, and due only because somebody ran it now: it fires once and has no
    // next run.
    [Fact]
    public async Task DispatchDueAsync_ACronNoDateMatches_FiresAndIsDueNoMore()
    {
        var store = StoreWithDue(Recurring() with { CronExpression = "0 0 30 2 *" });

        var delivered = await BuildDispatcher(store.Object, Probe(delivers: true), new CronValidator()).DispatchDueAsync(CancellationToken.None);

        delivered.ShouldBeTrue();
        store.Verify(s => s.UpdateLastRunAsync("home", "daily", It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DispatchDueAsync_WhenEmitFails_DoesNotMutateStore()
    {
        var oneShot = OneShot();
        var store = StoreWithDue(oneShot);
        var emitter = Probe(delivers: false);

        var delivered = await BuildDispatcher(store.Object, emitter).DispatchDueAsync(CancellationToken.None);

        delivered.ShouldBeFalse();
        store.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(
            s => s.UpdateLastRunAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DispatchDueAsync_WhenEmitSucceeds_DeletesOneShotSchedule()
    {
        var store = StoreWithDue(OneShot());
        var emitter = Probe(delivers: true);

        var delivered = await BuildDispatcher(store.Object, emitter).DispatchDueAsync(CancellationToken.None);

        delivered.ShouldBeTrue();
        store.Verify(s => s.DeleteAsync("home", "once", It.IsAny<CancellationToken>()), Times.Once);
    }

    // One warning per outage, not one per schedule per tick: an overnight disconnection with a
    // single due schedule used to produce thousands of identical lines. The retry semantics are
    // untouched — the schedule stays due either way.
    [Fact]
    public async Task DispatchDueAsync_AgentStaysDownAcrossTicks_WarnsOnce()
    {
        var store = StoreWithDue(OneShot());
        using var logs = CapturingLoggerProvider.ForLevel(LogLevel.Warning);
        var dispatcher = BuildDispatcher(store.Object, Probe(delivers: false), logs: logs);

        await dispatcher.DispatchDueAsync(CancellationToken.None);
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        logs.Messages.ShouldHaveSingleItem().ShouldContain("until delivery resumes");
    }

    // The other half of the muted warning: an operator who saw the outage line gets exactly one
    // line saying it ended, and a healthy dispatcher never mentions it at all.
    [Fact]
    public async Task DispatchDueAsync_DeliveryResumes_SaysSoOnce()
    {
        var store = StoreWithDue(OneShot());
        var probe = Probe(delivers: false);
        using var logs = CapturingLoggerProvider.ForLevel(LogLevel.Information);
        var dispatcher = BuildDispatcher(store.Object, probe, logs: logs);
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        probe.GoLive();
        await dispatcher.DispatchDueAsync(CancellationToken.None);
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        logs.Messages.Count(m => m.Contains("resumed")).ShouldBe(1);
    }

    // "Once per outage" has to hold for the second outage too. Recovery is not always a delivered
    // fire: the due one-shot is often gone by the time the agent is back, so the dispatcher sees
    // only quiet ticks. If the latch waited for a successful emit to clear, the next outage would
    // be silent — the one an operator most needs to see.
    [Fact]
    public async Task DispatchDueAsync_ASecondOutageAfterAQuietRecovery_WarnsAgain()
    {
        var due = new List<Schedule> { OneShot() };
        var store = Store();
        store.Setup(s => s.GetDueSchedulesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => due);
        using var logs = CapturingLoggerProvider.ForLevel(LogLevel.Warning);
        var dispatcher = BuildDispatcher(store.Object, Probe(delivers: false), logs: logs);

        await dispatcher.DispatchDueAsync(CancellationToken.None);

        // The agent comes back with nothing due — the fire it missed was handled elsewhere.
        due.Clear();
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        // And goes away again.
        due.Add(OneShot());
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        logs.Messages.Count(m => m.Contains("until delivery resumes")).ShouldBe(2);
    }

    [Theory]
    [InlineData(0)]
    public void ResolveInterval_NonPositive_ClampsToOneSecond(int seconds) =>
        ScheduleDispatcherService.ResolveInterval(seconds).ShouldBe(TimeSpan.FromSeconds(1));

    [Fact]
    public async Task DispatchDueAsync_NothingDue_ReturnsTrue()
    {
        var store = new Mock<IScheduleStore>();
        store.Setup(s => s.GetDueSchedulesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var delivered = await BuildDispatcher(store.Object, Probe(delivers: false)).DispatchDueAsync(CancellationToken.None);

        delivered.ShouldBeTrue();
    }

    // The schedule file has carried userId since the beginning and the fire never did: the field
    // was stored, listed and lost on the way to the agent. Drained from a real inbox, as the agent
    // drains it, so what is asserted is what the far end receives.
    [Fact]
    public async Task DispatchDueAsync_ScheduleWithAUserId_CarriesItOnTheNotification()
    {
        var store = StoreWithDue(OneShot() with { UserId = "fran" });
        var probe = Probe(delivers: true);

        await BuildDispatcher(store.Object, probe).DispatchDueAsync(CancellationToken.None);

        var fire = probe.Received().ShouldHaveSingleItem();
        fire.UserId.ShouldBe("fran");
        fire.Sender.ShouldBe("scheduler");
        fire.Origin.ShouldBe(new MessageOrigin(MessageOriginKind.Schedule, "once"));
    }

    private static Schedule OneShot() =>
        new() { Id = "once", TenantId = "home", AgentId = "jack", Prompt = "p", RunAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow };

    // The next run is reckoned on its household's clock. Not known just now, the schedule is left due and nothing is
    // fired; refused, it never will be known, and the server's own clock is what is left.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchDueAsync_ZoneNotAnswered_LeavesItDueOnAnOutage_AndTakesTheServersOnARefusal(bool outage)
    {
        var store = StoreWithDue(Recurring() with { Delegation = "a delegation" });
        var households = new Mock<IHouseholdConfiguration>();
        households.Setup(h => h.SettingsAsync("home", It.IsAny<HouseholdProof>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(outage
                ? AccountsAway.Failure()
                : new HouseholdConfigRefusedException(new HouseholdConfigRefused(HouseholdConfigRefusal.Unproven, "expired")));
        var emitter = Probe(delivers: true);

        await BuildDispatcher(store.Object, emitter, new CronValidator(), households: households.Object)
            .DispatchDueAsync(CancellationToken.None);

        emitter.Received().Count.ShouldBe(outage ? 0 : 1);
    }

    // One that cannot be fired sorts first at every tick, and took every household's schedules down with it.
    [Fact]
    public async Task DispatchDueAsync_AScheduleThatCannotBeFired_StopsNoOther_AndIsNamedOnce()
    {
        var store = Store();
        store.Setup(s => s.GetDueSchedulesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([OneShot() with { Id = "broken", DeliverTo = [null!] }, OneShot()]);
        using var logs = CapturingLoggerProvider.ForLevel(LogLevel.Error);
        var dispatcher = BuildDispatcher(store.Object, Probe(delivers: true), logs: logs);

        await dispatcher.DispatchDueAsync(CancellationToken.None);
        await dispatcher.DispatchDueAsync(CancellationToken.None);

        store.Verify(s => s.DeleteAsync("home", "once", It.IsAny<CancellationToken>()), Times.Exactly(2));
        logs.Messages.ShouldHaveSingleItem().ShouldContain("broken");
    }

    // Left as it was, what the agent has been handed would fire again once the server is back.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DispatchDueAsync_AStopAsAFireIsHandedOver_StillSettlesIt(bool recurring)
    {
        var schedule = recurring ? Recurring() : OneShot();
        var store = StoreWithDue(schedule);
        using var stopping = new CancellationTokenSource();
        List<CancellationToken> settledWith = [];
        store.Setup(s => s.DeleteAsync("home", schedule.Id, It.IsAny<CancellationToken>()))
            .Callback((string _, string _, CancellationToken ct) => settledWith.Add(ct));
        store.Setup(s => s.UpdateLastRunAsync("home", schedule.Id, It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, DateTime _, DateTime? _, CancellationToken ct) => settledWith.Add(ct));
        var emitter = Probe(delivers: true);

        await BuildDispatcher(store.Object, emitter, new CronValidator()).DispatchDueAsync(stopping.Token);

        emitter.Received().Count.ShouldBe(1);
        settledWith.ShouldHaveSingleItem().CanBeCanceled.ShouldBeFalse();
    }

    private static Schedule Recurring() =>
        new() { Id = "daily", TenantId = "home", AgentId = "jonas", Prompt = "p", CronExpression = "0 8 * * *", CreatedAt = DateTime.UtcNow };

    private static Mock<IScheduleStore> StoreWithDue(Schedule schedule)
    {
        var store = Store();
        store.Setup(s => s.GetDueSchedulesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([schedule]);
        return store;
    }

    // Whose schedules nobody else writes to.
    private static Mock<IScheduleStore> Store()
    {
        var store = new Mock<IScheduleStore>();
        store.Setup(s => s.TryBeginFireAsync(It.IsAny<Schedule>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return store;
    }

    // A real inbox and the real emitter rather than a mock: "delivers" is expressed the way
    // production expresses it — whether anyone has actually polled — so the test cannot claim a
    // combination the shared emitter would never produce.
    private static ChannelInboxProbe Probe(bool delivers) =>
        new("scheduling", DeliveryPolicy.GateOnLive, live: delivers);

    private static ScheduleDispatcherService BuildDispatcher(
        IScheduleStore store,
        ChannelInboxProbe emitter,
        ICronValidator? cron = null,
        TimeProvider? clock = null,
        CapturingLoggerProvider? logs = null,
        IHouseholdConfiguration? households = null) =>
        new(
            store,
            cron ?? new Mock<ICronValidator>().Object,
            emitter.Emitter,
            // Most of these schedules delegate nothing, so no household is asked about: a fire's zone from its
            // household is CallHouseholdTests'.
            households ?? new Mock<IHouseholdConfiguration>(MockBehavior.Strict).Object,
            new SchedulingSettings { RedisConnectionString = "x", Delivery = new DeliverySettings { DefaultDeliverTo = ["signalr"] } },
            logs is null
                ? new Mock<ILogger<ScheduleDispatcherService>>().Object
                : new LoggerFactory([logs]).CreateLogger<ScheduleDispatcherService>(),
            clock ?? TimeProvider.System);
}
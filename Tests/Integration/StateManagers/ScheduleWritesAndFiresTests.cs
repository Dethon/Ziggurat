using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Security.Signing;
using Domain.Tools;
using Domain.Tools.Scheduling.Vfs;
using Infrastructure.StateManagers;
using Infrastructure.Validation;
using Mcp.Hosting;
using McpServerScheduling.Services;
using McpServerScheduling.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.Mcp.Hosting;

namespace Tests.Integration.StateManagers;

// A schedule is written by the mount and by the dispatcher that fires it, on one Redis: whatever a rename, an edit or
// a delete lands between, the schedule is there under one id, and each time it is due fires once.
public sealed class ScheduleWritesAndFiresTests(RedisFixture fixture) : IClassFixture<RedisFixture>
{
    private static readonly DateTimeOffset _due = new(2026, 7, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly string _home = $"home-{Guid.NewGuid():N}";
    private readonly FakeTimeProvider _clock = new(_due);
    private readonly ChannelInboxProbe _agent = new("scheduling", DeliveryPolicy.GateOnLive);

    [Fact]
    public async Task ARenameWhoseWriteFails_LosesNoSchedule()
    {
        var store = new Interleaved(Store()) { Writing = () => throw new IOException("the store went away") };
        await Store().CreateAsync(Recurring());

        await Should.ThrowAsync<IOException>(() => RenameAsync(store));

        (await Store().ListAsync(_home)).ShouldHaveSingleItem().Id.ShouldBe("morning");
    }

    // The dispatcher has read it as due, the rename lands, and only then is it fired: under the id it no longer has,
    // and again under the new one on the next tick.
    [Fact]
    public async Task ARenameLandingBeforeTheFire_FiresOnce_UnderTheNewId()
    {
        var store = new Interleaved(Store()) { DueRead = () => RenameAsync(Store()) };
        await Store().CreateAsync(Recurring());

        await DispatchTwiceAsync(store);

        FiredIds().ShouldBe(["evening"]);
        (await Store().ListAsync(_home)).ShouldHaveSingleItem().Id.ShouldBe("evening");
    }

    // Emitted, and not yet advanced or deleted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARenameLandingAsItFires_FiresOnce_UnderOneId(bool recurring)
    {
        var store = new Interleaved(Store()) { Settling = () => RenameAsync(Store()) };
        await Store().CreateAsync(recurring ? Recurring() : OneShot());

        await DispatchTwiceAsync(store);

        FiredIds().ShouldBe(["morning"]);
        (await Store().ListAsync(_home)).Select(s => s.NextRunAt).ShouldBe(recurring ? [_due.UtcDateTime.AddDays(1)] : []);
    }

    // The mount has read it, the dispatcher fires it, and only then is what was read written back: due again at the
    // time that was just fired, or there again though its one time has passed.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AWriteReadBeforeTheFire_NeverPutsBackTheTimeThatFired(bool recurring, bool edited)
    {
        var store = new Interleaved(Store()) { Read = () => DispatchAsync(Store()) };
        await Store().CreateAsync(recurring ? Recurring() : OneShot());

        var refused = edited
            ? (await Mount(store).EditAsync("/jonas/morning/schedule.json", [new TextEdit("the news", "the weather")], CancellationToken.None))
                is FsResult<FsEditResult>.Err { Error: var edit } ? edit : null
            : (await RenameAsync(store)) is FsResult<FsMoveResult>.Err { Error: var move } ? move : null;
        await DispatchAsync(Store());

        FiredIds().ShouldBe(["morning"]);
        var kept = await Store().ListAsync(_home);
        if (recurring)
        {
            refused.ShouldBeNull();
            var schedule = kept.ShouldHaveSingleItem();
            (schedule.Id, schedule.Prompt, schedule.NextRunAt, schedule.LastRunAt).ShouldBe(edited
                ? ("morning", "read the weather", _due.UtcDateTime.AddDays(1), _due.UtcDateTime)
                : ("evening", "read the news", _due.UtcDateTime.AddDays(1), _due.UtcDateTime));
        }
        else
        {
            refused.ShouldNotBeNull().ErrorCode.ShouldBe(ToolError.Codes.NotFound);
            kept.ShouldBeEmpty();
        }
    }

    private Task<FsResult<FsMoveResult>> RenameAsync(IScheduleStore store) =>
        Mount(store).MoveAsync("/jonas/morning", "/jonas/evening", false, true, CancellationToken.None);

    private async Task DispatchTwiceAsync(IScheduleStore store)
    {
        await DispatchAsync(store);
        await DispatchAsync(store);
    }

    private Task<bool> DispatchAsync(IScheduleStore store) =>
        new ScheduleDispatcherService(
                store, new CronValidator(), _agent.Emitter, new Mock<IHouseholdConfiguration>(MockBehavior.Strict).Object,
                new SchedulingSettings { RedisConnectionString = "x", Delivery = new DeliverySettings { DefaultDeliverTo = ["signalr"] } },
                NullLogger<ScheduleDispatcherService>.Instance, _clock)
            .DispatchDueAsync(CancellationToken.None);

    private IEnumerable<string?> FiredIds() =>
        _agent.Received().Where(fire => fire.HouseholdId == _home).Select(fire => fire.Origin?.ScheduleId);

    private RedisScheduleStore Store() => new(fixture.Connection, _clock);

    private ScheduleFileSystem Mount(IScheduleStore store)
    {
        var agents = new MutableAgentCatalog();
        agents.Replace([new AgentCatalogEntry("jonas", "Jonas", null)]);
        return (ScheduleFileSystem)new ScheduleFileSystem(store, agents, new CronValidator(), _clock).For(new FileSystemCaller(
            new ConversationContext("jonas", "conv-1", "person", new ReplyTarget("signalr", "conv-1"),
                Principal: new Principal("signalr", "person", new Account(_home, "person")),
                Identity: IdentityClaims.Person("person", _home, "signalr", [])), null));
    }

    private Schedule Recurring() => new()
    {
        Id = "morning", TenantId = _home, AgentId = "jonas", Prompt = "read the news", CronExpression = "0 8 * * *",
        CreatedAt = _due.UtcDateTime.AddDays(-1), NextRunAt = _due.UtcDateTime
    };

    // Due later, and queued by `run_now` to run at once.
    private Schedule OneShot() => Recurring() with { CronExpression = null, RunAt = _due.UtcDateTime.AddHours(1) };

    // The store, with one other party's work done at a point in the middle of the first operation that reaches it.
    private sealed class Interleaved(IScheduleStore inner) : IScheduleStore
    {
        public Func<Task>? DueRead { get; set; }
        public Func<Task>? Read { get; set; }
        public Func<Task>? Settling { get; set; }
        public Action? Writing { get; init; }

        public Task<bool> CreateAsync(Schedule schedule, CancellationToken ct = default) => inner.CreateAsync(schedule, ct);

        public async Task<ScheduleReplaced> ReplaceAsync(Schedule was, Schedule now, CancellationToken ct = default)
        {
            Writing?.Invoke();
            return await inner.ReplaceAsync(was, now, ct);
        }

        public Task<bool> TryBeginFireAsync(Schedule due, CancellationToken ct = default) => inner.TryBeginFireAsync(due, ct);

        public Task EndFireAsync(string tenantId, string id, CancellationToken ct = default) => inner.EndFireAsync(tenantId, id, ct);

        public async Task<Schedule?> GetAsync(string tenantId, string id, CancellationToken ct = default)
        {
            var read = await inner.GetAsync(tenantId, id, ct);
            await OnceAsync(Read, () => Read = null);
            return read;
        }

        public async Task<IReadOnlyList<Schedule>> GetDueSchedulesAsync(DateTime asOf, CancellationToken ct = default)
        {
            var due = await inner.GetDueSchedulesAsync(asOf, ct);
            await OnceAsync(DueRead, () => DueRead = null);
            return due;
        }

        public async Task DeleteAsync(string tenantId, string id, CancellationToken ct = default)
        {
            await OnceAsync(Settling, () => Settling = null);
            await inner.DeleteAsync(tenantId, id, ct);
        }

        public async Task UpdateLastRunAsync(
            string tenantId, string id, DateTime lastRunAt, DateTime? nextRunAt, CancellationToken ct = default)
        {
            await OnceAsync(Settling, () => Settling = null);
            await inner.UpdateLastRunAsync(tenantId, id, lastRunAt, nextRunAt, ct);
        }

        public Task<IReadOnlyList<Schedule>> ListAsync(string tenantId, CancellationToken ct = default) =>
            inner.ListAsync(tenantId, ct);

        public Task<IReadOnlyList<Schedule>> ListEveryHouseholdAsync(CancellationToken ct = default) =>
            inner.ListEveryHouseholdAsync(ct);

        private static Task OnceAsync(Func<Task>? work, Action done)
        {
            done();
            return work?.Invoke() ?? Task.CompletedTask;
        }
    }
}
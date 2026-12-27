using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.StateManagers;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Integration.Migration;

public partial class HouseholdMigrationCommandTests
{
    [Fact]
    public async Task ASchedule_RunsAsTheAccountOfWhoeverWroteIt_OrAsTheOwnerWhereThatWasNobody()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var db = redis.Connection.GetDatabase();
        var byTelegram = await BeforeHouseholds.ScheduleAsync(db, Schedule(new Principal("telegram", fran.Telegram)));
        var byChatClient = await BeforeHouseholds.ScheduleAsync(db, Schedule(new Principal("signalr", ana.WebChat.ToUpperInvariant())));
        var byGuest = await BeforeHouseholds.ScheduleAsync(db, Schedule(new Principal("voice", "household")));
        var fromBefore = await BeforeHouseholds.ScheduleAsync(db, Schedule(null));

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var anaAccount = await rig.AccountOfAsync(ana.TelegramId);
        var home = franAccount.TenantId;
        var schedules = new RedisScheduleStore(redis.Connection);
        (await schedules.GetAsync(home, byTelegram.Id))!.CreatedBy.ShouldBe(new Principal("telegram", fran.Telegram, franAccount));
        (await schedules.GetAsync(home, byChatClient.Id))!.CreatedBy.ShouldBe(new Principal("signalr", anaAccount.UserId, anaAccount));
        (await schedules.GetAsync(home, byGuest.Id))!.CreatedBy.ShouldBe(new Principal("signalr", franAccount.UserId, franAccount));
        (await schedules.GetAsync(home, fromBefore.Id))!.CreatedBy.ShouldBe(new Principal("signalr", franAccount.UserId, franAccount));
        (await schedules.GetAsync(home, fromBefore.Id))!.Prompt.ShouldBe(fromBefore.Prompt);
    }

    // A schedule from before principals were recorded names nobody, but its write's tool result sits in a
    // topic after its writer's message. Given to the owner, it would fire into the owner's private topic,
    // unseen by who asked; a later write by somebody else wins.
    [Fact]
    public async Task ASchedule_WhoseWriterWasNeverRecorded_RunsAsThePersonWhoseConversationWroteIt()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var db = redis.Connection.GetDatabase();
        var threads = new RedisThreadStateStore(redis.Connection, new RetentionSettings(), TimeProvider.System);
        var anas = await BeforeHouseholds.ScheduleAsync(db, Schedule(null));
        var rewritten = await BeforeHouseholds.ScheduleAsync(db, Schedule(null));
        await ConversationWritingAsync(threads, ana.WebChat, DateTimeOffset.UtcNow.AddDays(-2), (anas.Id, "created"), (rewritten.Id, "created"));
        await ConversationWritingAsync(threads, fran.WebChat, DateTimeOffset.UtcNow.AddDays(-1), (rewritten.Id, "edited"));
        var neverWritten = await BeforeHouseholds.ScheduleAsync(db, Schedule(null));

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var anaAccount = await rig.AccountOfAsync(ana.TelegramId);
        var schedules = new RedisScheduleStore(redis.Connection);
        var home = franAccount.TenantId;
        (await schedules.GetAsync(home, anas.Id))!.CreatedBy.ShouldBe(new Principal("signalr", anaAccount.UserId, anaAccount));
        (await schedules.GetAsync(home, rewritten.Id))!.CreatedBy.ShouldBe(new Principal("signalr", franAccount.UserId, franAccount));
        (await schedules.GetAsync(home, neverWritten.Id))!.CreatedBy.ShouldBe(new Principal("signalr", franAccount.UserId, franAccount));
        output.ShouldContain($"{neverWritten.Id}", customMessage: "a schedule given to the owner is named, so the operator can tell whose it was");
    }

    // A fire before the upgrade opened a topic whose first message is the scheduler's, naming nobody; its
    // text is the schedule's prompt, so the topic is the writer's. One no prompt matches stays the owner's.
    [Fact]
    public async Task ATopicAScheduleFiredBeforeOwners_IsTheSchedulesWriters()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var db = redis.Connection.GetDatabase();
        var threads = new RedisThreadStateStore(redis.Connection, new RetentionSettings(), TimeProvider.System);
        var water = await BeforeHouseholds.ScheduleAsync(db, Schedule(null) with { Prompt = $"Recuérdale a Ana que beba agua {_tag}" });
        await ConversationWritingAsync(threads, ana.WebChat, DateTimeOffset.UtcNow.AddDays(-1), (water.Id, "created"));
        var fired = await TopicAsync(threads, firstSender: ServiceSenders.Scheduler, text: null, firstText: water.Prompt);
        var firedForNothing = await TopicAsync(threads, firstSender: ServiceSenders.Scheduler, firstText: $"A schedule since deleted {_tag}");

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var anaAccount = await rig.AccountOfAsync(ana.TelegramId);
        var home = franAccount.TenantId;
        (await threads.GetTopicAsync(home, fired.AgentId, fired.ChatId, fired.TopicId))!.OwnerId.ShouldBe(anaAccount.UserId);
        (await threads.GetTopicAsync(home, firedForNothing.AgentId, firedForNothing.ChatId, firedForNothing.TopicId))!
            .OwnerId.ShouldBe(franAccount.UserId);
    }

    [Fact]
    public async Task ASchedule_IsKeptUnderTheHomeHousehold_AndStillComesDue()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var db = redis.Connection.GetDatabase();
        var bins = await BeforeHouseholds.ScheduleAsync(db,
            Schedule(new Principal("telegram", fran.Telegram)) with { NextRunAt = DateTime.UtcNow.AddMinutes(-1) });
        var schedules = new RedisScheduleStore(redis.Connection);
        var elsewhere = Schedule(null) with { TenantId = $"elsewhere{_tag}" };
        await schedules.CreateAsync(elsewhere);

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var home = (await rig.AccountOfAsync(fran.TelegramId)).TenantId;
        (await schedules.ListAsync(home)).Where(s => s.Prompt.EndsWith(_tag, StringComparison.Ordinal))
            .Select(s => (s.Id, s.TenantId, s.Prompt)).ShouldBe([(bins.Id, home, bins.Prompt)]);
        (await schedules.GetDueSchedulesAsync(DateTime.UtcNow)).ShouldContain(s => s.Id == bins.Id && s.TenantId == home);
        (await db.KeyExistsAsync($"schedule:{bins.Id}")).ShouldBeFalse();
        (await db.SetContainsAsync("schedules", bins.Id)).ShouldBeFalse();
        (await schedules.GetAsync(elsewhere.TenantId, elsewhere.Id)).ShouldBe(elsewhere);
    }
}
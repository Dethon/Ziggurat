using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Domain.DTOs.WebChat;
using Domain.Metrics;
using Infrastructure.StateManagers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Observability;
using Observability.Hubs;
using Observability.Services;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Integration.Migration;

// The household migration run against seeded stores — the accounts service, Redis, a Sugary log and a
// voices folder — as the operator runs it once on deploy, and again after anything went wrong.
//   HouseholdMigrationCommandTests.cs                the whole run, and the dashboard's roll-ups
//   HouseholdMigrationCommandTests.People.cs         accounts, memories, logins, phones, voices, the Sugary log
//   HouseholdMigrationCommandTests.Schedules.cs      whose a schedule is, and where it is kept
//   HouseholdMigrationCommandTests.Topics.cs         whose a topic is, and where it is listed and searched
//   HouseholdMigrationCommandTests.Configuration.cs  the home's spaces, agents and keys
//   HouseholdMigrationCommandTests.Seed.cs           the home as the deployment held it, and running the command
public partial class HouseholdMigrationCommandTests(HouseholdMigrationRedisFixture redis)
    : IClassFixture<HouseholdMigrationRedisFixture>
{
    private const int Dimension = 4;
    private const string JackToken = "1001:jack-token-of-the-home";
    private const string JonasToken = "1002:jonas-token-of-the-home";

    private const string IdealistaKey = "idealista-key-of-the-home";
    private const string IdealistaSecret = "idealista-secret-of-the-home";

    // What the operator pipes into the run from the deployment's .env, which held them as BOTS__0,
    // BOTS__1 and IDEALISTA__*.
    private const string HomeKeys = $$"""
        {
          "telegramBots": { "jack": { "token": "{{JackToken}}" }, "jonas": { "token": "{{JonasToken}}" } },
          "idealista": { "apiKey": "{{IdealistaKey}}", "secret": "{{IdealistaSecret}}" }
        }
        """;

    private readonly string _tag = Guid.NewGuid().ToString("N")[..6];

    private long _telegram = Random.Shared.NextInt64(1_000_000, 9_000_000);

    [Fact]
    public async Task TheRollUpsFromBeforeHouseholds_AreTheHomeHouseholds_AddedToWhatItCountedSince()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        (await RunAsync(rig, fran, ana)).Exit.ShouldBe(0);
        var home = (await rig.AccountOfAsync(fran.TelegramId)).TenantId;
        var day = Day();
        var db = redis.Connection.GetDatabase();
        var collector = new MetricsCollectorService(
            redis.Connection, Mock.Of<IHubContext<MetricsHub>>(h => h.Clients.All == Mock.Of<IClientProxy>()),
            NullLogger<MetricsCollectorService>.Instance);
        await SeedLegacyRollUpsAsync(day, input: 100, error: $"Vault gone {_tag}");
        await collector.ProcessEventAsync(
            new TokenUsageEvent
            {
                Sender = "fran", Model = "z-ai/glm-5", InputTokens = 20, OutputTokens = 0, Cost = 0m,
                TenantId = home, Timestamp = Noon(day)
            },
            db);

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        output.ShouldContain("Metric roll-ups");
        var query = new MetricsQueryService(redis.Connection);
        (await query.GetSummaryAsync(MetricDateRange.Spanning(day, day), home)).InputTokens.ShouldBe(120);
        (await query.GetEventsAsync<TokenUsageEvent>(MetricKeys.Tokens, MetricDateRange.Spanning(day, day), home))
            .Select(e => e.InputTokens).ShouldBe([100, 20], ignoreOrder: true);
        (await query.GetRecentErrorsAsync(household: home)).ShouldContain(e => e.Message == $"Vault gone {_tag}");
        (await query.GetHouseholdsAsync()).ShouldContain(home);
        (await db.KeyExistsAsync(LegacyKey("totals", day))).ShouldBeFalse();
        (await db.KeyTimeToLiveAsync(MetricKeys.Daily(MetricKeys.Tokens, home, day))).ShouldNotBeNull();
    }

    // The dry run counts exactly the changes the run then makes.
    [Fact]
    public async Task ADryRun_ReportsEveryStepsMoves_AndWritesNothingAnywhere()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        await SeedTheHomeAsync(rig, fran, ana);
        var before = await SnapshotAsync(rig);

        var (exit, output) = await RunAsync(rig, fran, ana, input: HomeKeys, "--dry-run", "--home-keys", "-");

        exit.ShouldBe(0, output);
        output.ShouldContain("dry run");
        output.ShouldNotContain("nothing to move");
        output.ShouldContain("telegramBots: jack, jonas");
        output.ShouldContain($"'{fran.Telegram}'");
        output.ShouldContain($"'{fran.Voice}' renamed");
        var wouldBe = Changes(output, "would be made");
        (await SnapshotAsync(rig)).ShouldBe(before);
        var run = await RunAsync(rig, fran, ana, input: HomeKeys, "--home-keys", "-");
        run.Exit.ShouldBe(0, run.Output);
        Changes(run.Output, "made").ShouldBe(wouldBe, run.Output);
    }

    [Fact]
    public async Task AfterTheRun_ASignedInPersonSeesTheirTopicsSchedulesAndSpaces()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var before = await SeedTheHomeAsync(rig, fran, ana);

        var (exit, output) = await RunAsync(rig, fran, ana, input: HomeKeys, "--home-keys", "-");

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var anaAccount = await rig.AccountOfAsync(ana.TelegramId);
        var home = anaAccount.TenantId;
        await using var chatClient = rig.Reader(ConfigurationReader.ChatClient);
        (await chatClient.SpacesAsync(home, await rig.SignedInAsync(anaAccount), CancellationToken.None)).Spaces
            .Select(s => (s.Slug, s.Name)).ShouldBe([("default", "Main"), ("x", "X")]);

        var threads = new RedisThreadStateStore(redis.Connection, new RetentionSettings(), TimeProvider.System);
        var anaSees = new TopicViewer(anaAccount.UserId, home);
        (await threads.GetTopicPageAsync("jonas", "default", anaSees, null, 500)).Topics
            .ShouldContain(t => t.TopicId == before.Dinner.TopicId && t.OwnerId == anaAccount.UserId);
        (await threads.GetTopicPageAsync("jonas", "x", anaSees, null, 500)).Topics
            .ShouldContain(t => t.TopicId == before.Trip.TopicId && t.OwnerId == franAccount.UserId);
        IReadOnlyList<TopicMetadata> found = [];
        await Eventually.Until(
            async () => (found = (await threads.SearchTopicsAsync("jonas", "default", anaSees, $"quince{_tag}", null, 10)).Topics)
                .Count > 0,
            "the moved topic to be found by what was said in it");
        found.Select(t => t.TopicId).ShouldBe([before.Dinner.TopicId]);
        (await threads.GetTopicByChatIdAndThreadIdAsync("jonas", before.Dinner.ChatId, before.Dinner.ThreadId))
            .ShouldNotBeNull().TopicId.ShouldBe(before.Dinner.TopicId);

        var schedules = new RedisScheduleStore(redis.Connection);
        (await schedules.ListAsync(home)).Where(s => s.Prompt.EndsWith(_tag, StringComparison.Ordinal))
            .Select(s => (s.Id, s.CreatedBy?.Account))
            .ShouldBe([(before.Bins.Id, franAccount), (before.Nobodys.Id, franAccount)], ignoreOrder: true);
        (await schedules.GetDueSchedulesAsync(DateTime.UtcNow)).ShouldContain(s => s.Id == before.Bins.Id && s.TenantId == home);

        var push = new RedisPushSubscriptionStore(redis.Connection);
        (await push.GetBySpaceAsync(home, "default")).ShouldContain((anaAccount.UserId, before.AnasPhone));
        (await push.GetBySpaceAsync(home, "x")).ShouldContain((franAccount.UserId, before.FransPhone));

        await using var agent = rig.Reader(ConfigurationReader.Agent);
        await using var telegram = rig.Reader(ConfigurationReader.Telegram);
        await using var idealista = rig.Reader(ConfigurationReader.Idealista);
        var configured = await agent.ForAgentAsync(home, CancellationToken.None);
        configured.IsHome.ShouldBeTrue();
        configured.Agents.Agents.Select(a => a.Id).ShouldBe(["jack", "jonas", "nabu", "sugary"]);
        configured.Features.Idealista.ShouldBeTrue();
        (await telegram.TelegramBotsAsync(CancellationToken.None)).Where(b => b.HouseholdId == home).Select(b => b.AgentId)
            .ShouldBe(["jack", "jonas"], ignoreOrder: true);
        (await idealista.IdealistaKeysAsync(home, MigrationRig.IdealistaCall(anaAccount), CancellationToken.None))
            .ShouldBe(new IdealistaKeys(IdealistaKey, IdealistaSecret));
    }

    [Fact]
    public async Task RunningItAgain_ChangesNothingAndSaysSo()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        await SeedTheHomeAsync(rig, fran, ana);
        var first = await RunAsync(rig, fran, ana, input: HomeKeys, "--home-keys", "-");
        first.Exit.ShouldBe(0, first.Output);
        var migrated = await SnapshotAsync(rig);

        var (exit, output) = await RunAsync(rig, fran, ana, input: HomeKeys, "--home-keys", "-");

        exit.ShouldBe(0, output);
        output.ShouldContain("Nothing changed");
        output.ShouldNotContain("/accounts/enroll/");
        (await SnapshotAsync(rig)).ShouldBe(migrated);
    }

    [Fact]
    public async Task ARunNamingSomebodyTheFileDoesNotList_MigratesNothing()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        await SeedTheHomeAsync(rig, fran, ana);
        var before = await SnapshotAsync(rig);

        var (exit, output) = await rig.RunAsync(
            new[] { Entry(fran), Entry(ana) },
            ["--operator", fran.Name, "--owner", fran.Name, "--sugary", $"Bea-{_tag}"]);

        exit.ShouldBe(2);
        output.ShouldContain($"Bea-{_tag} is not one of the people listed");
        (await SnapshotAsync(rig)).ShouldBe(before);
    }
}
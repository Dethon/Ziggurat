using Accounts.Configuration;
using Accounts.Store;
using Domain.DTOs.Household;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using StackExchange.Redis;
using Tests.Unit.Deployment;

namespace Tests.Integration.Migration;

public partial class HouseholdMigrationCommandTests
{
    // The chat client's spaces were one list in its own settings; each opens on the agent picked in it.
    [Fact]
    public async Task TheHomeHouseholdsSpaces_AreTheChatClientsList()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var home = (await rig.AccountOfAsync(fran.TelegramId)).TenantId;
        var spaces = await rig.Accounts.Service<HouseholdConfigStore>().ReadAsync(home, HouseholdSections.SpacesSchema, CancellationToken.None);
        spaces.ShouldNotBeNull().Spaces.Select(s => (s.Slug, s.Name, s.AccentColor, s.DefaultAgent, s.Order))
            .ShouldBe([("default", "Main", "#e9601f", (string?)null, 0), ("x", "X", "#e3c727", (string?)null, 1)]);
    }

    [Fact]
    public async Task AHomeHouseholdThatSavedItsSpaces_KeepsThem()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var store = rig.Accounts.Service<HouseholdConfigStore>();
        var home = await rig.HomeHouseholdAsync();
        var kitchen = new SpacesSection { Spaces = [HouseholdSpace.Default with { Slug = "kitchen", Name = "Kitchen" }] };
        (await store.SaveAsync(home, HouseholdSections.SpacesSchema, HouseholdSections.SpacesSchema.Write(kitchen), CancellationToken.None))
            .ShouldBeOfType<SectionSave.Saved>();

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        (await store.ReadAsync(home, HouseholdSections.SpacesSchema, CancellationToken.None)).ShouldNotBeNull().Spaces.Select(s => s.Slug)
            .ShouldBe(["kitchen"]);
        output.ShouldContain("already saved");
    }

    // Every feature includes Idealista, which a new household starts without.
    [Fact]
    public async Task TheHomeHousehold_IsGivenTheDeploymentsZone_TodaysAgents_AndEveryFeature()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var home = (await rig.AccountOfAsync(fran.TelegramId)).TenantId;
        var store = rig.Accounts.Service<HouseholdConfigStore>();
        var settings = (await store.ReadAsync(home, HouseholdSections.SettingsSchema, CancellationToken.None)).ShouldNotBeNull();
        settings.TimeZone.ShouldBe(TimeZoneInfo.Local.Id);
        settings.Language.ShouldBeNull();
        var agents = (await store.ReadAsync(home, HouseholdSections.AgentsSchema, CancellationToken.None)).ShouldNotBeNull();
        agents.DefaultAgent.ShouldBe("jonas");
        agents.Agents.Select(a => a.Id).ShouldBe(["jack", "jonas", "nabu", "sugary"]);
        HouseholdSections.AgentsSchema.Write(agents).ToJsonString()
            .ShouldBe(HouseholdSections.AgentsSchema.Write(HomeAgents.Section()).ToJsonString());
        (await store.ReadAsync(home, HouseholdSections.FeaturesSchema, CancellationToken.None))
            .ShouldBe(new FeaturesSection { Idealista = true });
        output.ShouldContain("jack, jonas, nabu, sugary");
    }

    [Fact]
    public async Task AHomeHouseholdThatSavedItsAgents_KeepsThem()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var store = rig.Accounts.Service<HouseholdConfigStore>();
        var home = await rig.HomeHouseholdAsync();
        var own = new AgentsSection { Agents = [new HouseholdAgent { Id = "ana", Template = "jonas", Name = "Ana" }] };
        (await store.SaveAsync(home, HouseholdSections.AgentsSchema, HouseholdSections.AgentsSchema.Write(own), CancellationToken.None))
            .ShouldBeOfType<SectionSave.Saved>();

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        (await store.ReadAsync(home, HouseholdSections.AgentsSchema, CancellationToken.None)).ShouldNotBeNull().Agents
            .Select(a => a.Id).ShouldBe(["ana"]);
    }

    // Each bot is bound to the agent it always answered as; Idealista's key answers only a call made for
    // one of the household's people.
    [Fact]
    public async Task TheHomesKeys_AreSealed_AndEachAnsweredToItsOwnServer()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());

        var (exit, output) = await RunAsync(rig, fran, ana, input: HomeKeys, "--home-keys", "-");

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var home = franAccount.TenantId;
        await using var telegram = rig.Reader(ConfigurationReader.Telegram);
        await using var idealista = rig.Reader(ConfigurationReader.Idealista);
        (await telegram.TelegramBotsAsync(CancellationToken.None)).Where(b => b.HouseholdId == home)
            .ShouldBe([new HouseholdTelegramBot(home, "jack", JackToken), new HouseholdTelegramBot(home, "jonas", JonasToken)],
                ignoreOrder: true);
        (await idealista.IdealistaKeysAsync(home, MigrationRig.IdealistaCall(franAccount), CancellationToken.None))
            .ShouldBe(new IdealistaKeys(IdealistaKey, IdealistaSecret));
        await using (var db = await rig.Accounts.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync())
        {
            var stored = (await db.HouseholdSections.SingleAsync(s => s.TenantId == home && s.Section == HouseholdSections.Keys)).Document;
            new[] { JackToken, JonasToken, IdealistaKey, IdealistaSecret }.ShouldAllBe(secret => !stored.Contains(secret));
        }

        output.ShouldContain("jack, jonas");
        output.ShouldContain("Idealista");
        new[] { JackToken, JonasToken, IdealistaKey, IdealistaSecret }.ShouldAllBe(secret => !output.Contains(secret));
    }

    // Idealista's server stayed on through the deploy, so the operator may have saved its keys already.
    [Fact]
    public async Task AnIdealistaKeySavedBeforeTheRun_IsKept_AndTheBotsAreSeededBesideIt()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var store = rig.Accounts.Service<HouseholdConfigStore>();
        var home = await rig.HomeHouseholdAsync();
        var own = new KeysSection { Idealista = new IdealistaKeys("idealista-set-by-hand", "secret-set-by-hand") };
        (await store.SaveAsync(home, HouseholdSections.KeysSchema, HouseholdSections.KeysSchema.Write(own), CancellationToken.None))
            .ShouldBeOfType<SectionSave.Saved>();

        var (exit, output) = await RunAsync(rig, fran, ana, input: HomeKeys, "--home-keys", "-");

        exit.ShouldBe(0, output);
        var keys = (await store.ReadAsync(home, HouseholdSections.KeysSchema, CancellationToken.None)).ShouldNotBeNull();
        keys.Idealista.ShouldBe(own.Idealista);
        keys.TelegramBots.Select(b => (b.Key, b.Value.Token)).ShouldBe([("jack", JackToken), ("jonas", JonasToken)], ignoreOrder: true);
        output.ShouldContain("Idealista's keys the household already held are kept");
    }

    // So the steps before and after still run.
    [Fact]
    public async Task ARunGivenNoKeys_SeedsNone_AndSaysHow()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        output.ShouldContain("--home-keys");
        await using var db = await rig.Accounts.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        (await db.HouseholdSections.AnyAsync(s => s.Section == HouseholdSections.Keys)).ShouldBeFalse();
    }

    // One rig for every file: a run that migrates nothing leaves the next what the first found, and a rig
    // (an accounts service and a migrated Sugary store) a file was most of what this cost.
    [Fact]
    public async Task AKeysFileThatIsNotTheHomesKeys_MigratesNothing()
    {
        string[] files =
        [
            """{ "telegramBots": { "jack": "1001:jack-token" } }""",
            """{ "telegramBots": { "Jack": { "token": "1001:jack-token" } } }""",
            """{ "telegramBots": { "jack": { "token": "" } } }""",
            """{ "idealista": { "apiKey": "1001:jack-token" } }""",
            """{ "idealista": { "apiKey": "1001:jack-token", "secret": " " } }""",
            """{ "openRouter": { "apiKey": "1001:jack-token" } }""",
            "not json 1001:jack-token"
        ];
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());

        foreach (var file in files)
        {
            var (exit, output) = await RunAsync(rig, fran, ana, input: file, "--home-keys", "-");

            exit.ShouldBe(2, $"{file}: {output}");
            output.ShouldContain("nothing was migrated", customMessage: file);
            output.ShouldNotContain("1001:jack-token", customMessage: file);
            await using var db = await rig.Accounts.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
            (await db.Users.CountAsync()).ShouldBe(0, file);
        }
    }
}
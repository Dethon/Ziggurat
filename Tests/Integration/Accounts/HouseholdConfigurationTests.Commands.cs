using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Accounts.Commands;
using Accounts.Store;
using Accounts.Tunnels;
using Domain.DTOs.Household;
using Domain.Security.Sealing;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using StackExchange.Redis;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Accounts;

public partial class HouseholdConfigurationTests
{
    [Fact]
    public async Task ASave_IsAnnouncedToEveryReader()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        var heard = await ListenAsync(household);

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Features, """{ "schemaVersion": 1, "memory": false }""");

        exit.ShouldBe(0, output);
        output.ShouldContain("readers were told");
        await Eventually.Until(() => heard.Contains(new HouseholdConfigSaved(household, HouseholdSections.Features)), "the save's announcement");
    }

    [Fact]
    public async Task ASaveWithNoRedisToTellItsReaders_StandsAndSaysSo()
    {
        await using var server = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = Agent }
        });
        var household = await server.SeedHouseholdAsync("Casa");

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Features, """{ "memory": false }""");

        exit.ShouldBe(1, output);
        output.ShouldContain("not told");
        (await AgentViewAsync(server, household)).Features.Memory.ShouldBeFalse();
    }

    [Fact]
    public async Task Get_PrintsEverySecretAsSealed_AndNeverItsValue()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);

        var (exit, output) = await server.RunAsync(
            AccountsCommand.GetHouseholdConfig, "--household", household, "--section", HouseholdSections.Keys);

        exit.ShouldBe(0, output);
        foreach (var secret in new[] { OpenRouterKey, IdealistaKey, IdealistaSecret, JackToken })
        {
            output.ShouldNotContain(secret);
        }

        var printed = JsonDocument.Parse(output).RootElement;
        printed.GetProperty("openRouter").GetProperty("apiKey").GetProperty("sealed").GetBoolean().ShouldBeTrue();
        printed.GetProperty("telegramBots").GetProperty("jack").GetProperty("token").GetProperty("sealed").GetBoolean().ShouldBeTrue();
    }

    // What get prints can be edited and set again without retyping a key it did not change.
    [Fact]
    public async Task Set_KeepsAStoredSecretWhereTheFileSaysSealed()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);
        var printed = JsonNode.Parse((await server.RunAsync(
            AccountsCommand.GetHouseholdConfig, "--household", household, "--section", HouseholdSections.Keys)).Output)!;
        printed["idealista"]!["secret"] = "a-new-idealista-secret";

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Keys, printed.ToJsonString());

        exit.ShouldBe(0, output);
        (await AgentViewAsync(server, household)).OpenRouterApiKey.ShouldBe(OpenRouterKey);
        (await AskAsync<HouseholdConfigAnswer<IdealistaKeys>>(server, Idealista, HouseholdConfigProtocol.IdealistaView,
                new HouseholdConfigQuery(CallToken: CallToken("mcp-idealista", household, person)))).Section
            .ShouldBe(new IdealistaKeys(IdealistaKey, "a-new-idealista-secret"));
        (await AskAsync<HouseholdTelegramBots>(server, Telegram, HouseholdConfigProtocol.TelegramBotsView, new { })).Bots
            .ShouldBe([new HouseholdTelegramBot(household, "jack", JackToken)]);
    }

    public static TheoryData<string, string, string> DocumentsThatAreNotTheirSection => new()
    {
        { HouseholdSections.Settings, """{ "name": "Casa", "timeZone": "Mars/Olympus" }""", "Mars/Olympus" },
        { HouseholdSections.Settings, """{ "name": "Casa", "timezone": "Europe/Madrid", "tz": "x" }""", "tz" },
        { HouseholdSections.Features, """{ "schemaVersion": 99 }""", "schema version 99" },
        { HouseholdSections.Agents, """{ "agents": [ { "id": "jonas" } ] }""", "exactly one" },
        { HouseholdSections.Agents,
            """{ "agents": [ { "id": "jack", "definition": { "id": "jack", "name": "Jack", "model": "m", "mcpServerEndpoints": [], "telegramBotToken": "1:x" } } ] }""",
            "keys section" },
        { HouseholdSections.Agents, """{ "defaultAgent": "nabu", "agents": [] }""", "nabu" },
        { HouseholdSections.Spaces, """{ "spaces": [] }""", "at least one space" },
        { HouseholdSections.Keys, """{ "openRouter": { "apiKey": { "sealed": "AgAAAA==" } } }""", "cannot be set" },
        { HouseholdSections.Keys, """{ "openRouter": { "apiKey": { "sealed": true } } }""", "none is stored" }
    };

    [Theory]
    [MemberData(nameof(DocumentsThatAreNotTheirSection))]
    public async Task Set_RefusesADocumentThatIsNotItsSection_AndSavesNothing(string section, string document, string why)
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");

        var (exit, output) = await SetAsync(server, household, section, document);

        exit.ShouldBe(2, output);
        output.ShouldContain("nothing was saved");
        output.ShouldContain(why);
        await using var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        (await db.HouseholdSections.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Set_WithASecretAndNoMasterKey_SavesNothing()
    {
        await using var server = await AccountsServer.StartAsync(s => s with { HouseholdConfig = new() });
        var household = await server.SeedHouseholdAsync("Casa");

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Keys, _keys);

        exit.ShouldBe(1, output);
        output.ShouldContain("no master key");
        output.ShouldNotContain(OpenRouterKey);
        await using var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        (await db.HouseholdSections.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Set_ForAHouseholdThatDoesNotExist_SavesNothing()
    {
        await using var server = await StartAsync();

        var (exit, output) = await SetAsync(server, "0123456789abcdef0123456789abcdef", HouseholdSections.Features, "{}");

        exit.ShouldBe(1, output);
        output.ShouldContain("no household");
    }

    // A stack being set up knows its home only as the home.
    [Fact]
    public async Task SetAndGet_TheHouseholdCalledHome_IsTheHomeHousehold()
    {
        await using var server = await StartAsync();
        var home = (await server.MintOperatorAsync("Fran")).TenantId;

        var (exit, output) = await SetAsync(server, "home", HouseholdSections.Features, """{ "idealista": true }""");
        var (_, printed) = await server.RunAsync(server.Settings, "",
            AccountsCommand.GetHouseholdConfig, "--household", "home", "--section", HouseholdSections.Features);

        exit.ShouldBe(0, output);
        output.ShouldContain(home);
        (await AgentViewAsync(server, home)).Features.Idealista.ShouldBeTrue();
        printed.ShouldContain("\"idealista\": true");
    }

    // The stored sections stay byte for byte what they were, and open under the new master alone.
    [Fact]
    public async Task RotatingTheMasterKey_RewrapsTheDataKeys_AndEverySecretStillOpens()
    {
        var previous = AccountsServer.MasterKey;
        var current = Convert.ToBase64String(SealingKey.Generate().Export());
        await using var before = await StartAsync(previous);
        var household = await before.SeedHouseholdAsync("Casa");
        await SetAsync(before, household, HouseholdSections.Keys, _keys);
        var sealedBefore = await StoredAsync(before, household, HouseholdSections.Keys);
        var rotated = before.Settings with { HouseholdConfig = new() { MasterKey = current } };

        var (exit, output) = await before.RunAsync(rotated, previous + "\n", AccountsCommand.RewrapHouseholdKeys);
        var rerun = await before.RunAsync(rotated, previous, AccountsCommand.RewrapHouseholdKeys);

        exit.ShouldBe(0, output);
        output.ShouldContain("Rewrapped 1 household data key");
        output.ShouldNotContain(previous);
        rerun.Exit.ShouldBe(0, rerun.Output);
        rerun.Output.ShouldContain("Rewrapped 0 household data key");
        (await StoredAsync(before, household, HouseholdSections.Keys)).ShouldBe(sealedBefore);
        await using (var after = await StartAsync(current, before.Directory))
        {
            (await AgentViewAsync(after, household)).OpenRouterApiKey.ShouldBe(OpenRouterKey);
        }

        // The service still holding the previous key says why it cannot answer rather than guessing.
        var stale = await PostAsync(before, Agent, HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(household, AgentToken()));
        (await RefusalAsync(stale, HttpStatusCode.ServiceUnavailable)).Reason.ShouldBe(HouseholdConfigRefusal.SecretsUnavailable);
    }

    [Fact]
    public async Task RewrappingWithAKeyThatWrappedNothing_ChangesNothing()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);
        var stranger = Convert.ToBase64String(SealingKey.Generate().Export());
        var rotated = server.Settings with { HouseholdConfig = new() { MasterKey = Convert.ToBase64String(SealingKey.Generate().Export()) } };

        var (exit, output) = await server.RunAsync(rotated, stranger, AccountsCommand.RewrapHouseholdKeys);

        exit.ShouldBe(1, output);
        output.ShouldContain("neither");
        (await AgentViewAsync(server, household)).OpenRouterApiKey.ShouldBe(OpenRouterKey);
    }

    // Each changes what the agent's view names, so its next turn reads the view again rather than within
    // its cache's lifetime.
    [Fact]
    public async Task MintingAndRevokingATunnelCredential_AreEachAnnouncedToEveryReader()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        var heard = await ListenAsync(household);
        var credentials = server.Service<TunnelCredentialStore>();

        var minted = await credentials.MintAsync(household, "vault", CancellationToken.None);
        await Eventually.Until(() => heard.Count == 1, "the mint's announcement");
        await credentials.RevokeAsync(minted!.Id, household, CancellationToken.None);
        await Eventually.Until(() => heard.Count == 2, "the revocation's announcement");

        heard.ShouldAllBe(saved => saved == new HouseholdConfigSaved(household, HouseholdConfigProtocol.OwnServersChanged));
    }
}
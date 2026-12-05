using System.Text.Json.Nodes;
using Domain.Metrics;
using Infrastructure.StateManagers;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Smoke;

public sealed partial class StackSmokeTests
{
    // One conversation the whole way, a real model included; the deployment's key pays for the home's turns.
    [SkippableFact]
    public async Task ASignedInPerson_GetsAReplyFromTheHomesAgent_ItsTopicAndItsUsageUnderTheHome()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var since = DateTimeOffset.UtcNow;
        var tag = $"Smoke {Guid.NewGuid().ToString("N")[..4]}";
        var agent = HomeAgents().Single(a => a.Id == "jonas");

        await InChatAsync(agent.Name, async page =>
        {
            await SayAsync(page, $"{tag}: reply with one short sentence.");

            // A refused turn is answered too, as an error message with text in it.
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").First)
                .Not.ToBeEmptyAsync(new LocatorAssertionsToBeEmptyOptions { Timeout = 180_000 });
            await Assertions.Expect(page.Locator(".chat-message.error")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".chat-message.assistant:not(.error) .message-content").First)
                .Not.ToBeEmptyAsync();

            // A page opened again holds nothing but what the hub lists for the person's household.
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await Assertions.Expect(page.Locator(".topic-item", new PageLocatorOptions { HasText = tag }))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });
        });

        (await stack.TopicsAsync(stack.Home, agent.Id)).ShouldContain(t => t.Name.StartsWith(tag));

        // The roll-ups key an agent by id and carry the name it goes by (AgentSpec.MetricsAgentName); the
        // deployment's own scope holds none of the turn's calls, though its key paid for them.
        await Eventually.Until(async () => (await UsageAsync(stack.Home, since))
                .Any(u => u.AgentId == agent.Id && u.AgentName == agent.Name && u.Model == agent.Model
                          && u.Sender == stack.MemberName),
            $"{agent.Name}'s reply on {agent.Model} counted under the home household");
        (await UsageAsync(MetricKeys.Deployment, since))
            .ShouldNotContain(u => u.Sender == stack.MemberName || u.AgentId == agent.Name || u.AgentId == agent.Id);
    }

    // jack and nabu exist only where the migration seeded the home's agents; a household that saved
    // none runs the two templates.
    [SkippableFact]
    public async Task TheChatClient_OffersTheHomesAgents_ByTheNamesTheMigrationSeeded()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        await InChatAsync(agent: null, async page =>
        {
            var offered = page.Locator(".agent-seg");
            await Assertions.Expect(offered).ToHaveCountAsync(HomeAgents().Count);
            foreach (var (_, name, _) in HomeAgents())
            {
                await Assertions.Expect(offered.Filter(new LocatorFilterOptions { HasText = name })).ToHaveCountAsync(1);
            }
        });
    }

    // A deployment from before principals recorded no writer; the migration finds the person in the topic
    // that wrote it rather than the owner, who would then receive it in a private topic its writer never sees.
    [SkippableFact]
    public async Task AScheduleWrittenBeforePrincipals_RunsAsThePersonWhoseTopicWroteIt()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var schedule = JsonNode.Parse(await stack.RedisAsync("GET", RedisScheduleStore.ScheduleKey(stack.Home, WrittenInATopic)))!;
        var topic = JsonNode.Parse(await stack.RedisAsync("GET",
            RedisThreadStateStore.TopicKey(stack.Home, "jonas", 7001, "smoke-writers-topic")))!;
        var writer = topic["OwnerId"]!.GetValue<string>();
        topic["OwnerName"]!.GetValue<string>().ShouldBe("Smoke Writer");
        schedule["CreatedBy"]!["Account"]!["UserId"]!.GetValue<string>().ShouldBe(writer);
        schedule["Delegation"]!.GetValue<string>().ShouldNotBeNullOrEmpty();

        // A topic one of its fires opened before the upgrade is theirs too, not the owner's.
        var fired = JsonNode.Parse(await stack.RedisAsync("GET",
            RedisThreadStateStore.TopicKey(stack.Home, "jonas", 7003, "smoke-fired-topic")))!;
        fired["OwnerId"]!.GetValue<string>().ShouldBe(writer);
    }

    [SkippableFact]
    public async Task AScheduleFromBeforeHouseholds_IsKeptUnderTheHome_AndDelegatedAsItsWriter()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        (await stack.RedisAsync("SISMEMBER", RedisScheduleStore.HouseholdSetKey(stack.Home), BeforeHouseholds)).ShouldBe("1");
        (await stack.RedisAsync("ZSCORE", RedisScheduleStore.DueSetKey, RedisScheduleStore.DueMember(stack.Home, BeforeHouseholds)))
            .ShouldNotBeEmpty();
        var schedule = JsonNode.Parse(await stack.RedisAsync("GET", RedisScheduleStore.ScheduleKey(stack.Home, BeforeHouseholds)))!;
        schedule["Delegation"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
        schedule["CreatedBy"]!["Account"]!["TenantId"]!.GetValue<string>().ShouldBe(stack.Home);

        (await stack.RedisAsync("EXISTS", $"schedule:{BeforeHouseholds}")).ShouldBe("0");
        (await stack.RedisAsync("SISMEMBER", "schedules", BeforeHouseholds)).ShouldBe("0");
    }

    // The word is written here, so the model cannot know it otherwise.
    [SkippableFact]
    public async Task ASignedInPerson_GetsAReplyThatReadsTheVaultThroughItsTunnel()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        await KitConnectedAsync();
        var tag = Guid.NewGuid().ToString("N")[..4];
        var word = $"smoke{Guid.NewGuid():N}"[..17];
        var note = $"smoke-{tag}.md";
        await File.WriteAllTextAsync(Path.Combine(KitVault, note), $"{word}\n");

        await InChatAsync(agent: "Jonas", async page =>
        {
            await SayAsync(page, $"Smoke {tag}: read the note {note} in the vault and reply with the one word written in it, nothing else.");

            await Assertions.Expect(page.Locator(".chat-message.assistant:not(.error) .message-content", new PageLocatorOptions { HasText = word }).First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 180_000 });
            await Assertions.Expect(page.Locator(".chat-message.error")).ToHaveCountAsync(0);
        });
    }

    // The outpost binary on the kit's machine, read by the home's Jonas, which uses outposts. The word is
    // written here, so the reply has it only from the machine.
    [SkippableFact]
    public async Task AMachineRunningTheOutpost_IsReadByTheAgentThroughItsTunnel()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        await Eventually.Until(async () => (await stack.ConnectedKitServersAsync()).Contains(SmokeStack.Outpost),
            "the kit's machine connected through its tunnel");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var word = $"machine{Guid.NewGuid():N}"[..17];
        var file = $"smoke-{tag}.txt";
        await File.WriteAllTextAsync(Path.Combine(KitMachine, file), $"{word}\n");

        await InChatAsync(agent: "Jonas", async page =>
        {
            await SayAsync(page,
                $"Smoke {tag}: read the file /machine/{file} on the machine {SmokeStack.OutpostName} and reply with the one word written in it, nothing else.");

            await Assertions.Expect(page.Locator(".chat-message.assistant:not(.error) .message-content", new PageLocatorOptions { HasText = word }).First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 180_000 });
            await Assertions.Expect(page.Locator(".chat-message.error")).ToHaveCountAsync(0);
        });
    }

    // As the household migration seeds them (HouseholdMigration/Home/agents.json).
    private static IReadOnlyList<(string Id, string Name, string Model)> HomeAgents() =>
    [
        .. JsonNode.Parse(File.ReadAllText(Path.Combine(TestHelpers.FindSolutionRoot(), "HouseholdMigration", "Home", "agents.json")))!
            ["agents"]!.AsArray()
            .Select(entry => entry!["definition"]!)
            .Select(definition => (definition["id"]!.GetValue<string>(), definition["name"]!.GetValue<string>(),
                definition["model"]!.GetValue<string>()))
    ];
}
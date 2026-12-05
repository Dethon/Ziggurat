using Domain.DTOs;
using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Integration.Migration;

public partial class HouseholdMigrationCommandTests
{
    [Fact]
    public async Task ATopicFromBeforeOwners_IsSharedAndOwnedByWhoeverStartedIt_OrByTheOwner()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var threads = new RedisThreadStateStore(redis.Connection, new RetentionSettings(), TimeProvider.System);
        var anasTopic = await TopicAsync(threads, firstSender: ana.WebChat);
        var guestsTopic = await TopicAsync(threads, firstSender: $"Salón-{_tag}");
        var someonesPrivate = await TopicAsync(threads, firstSender: ana.WebChat,
            owned: t => t with { OwnerId = "0123456789abcdef0123456789abcdef", TenantId = "home", OwnerName = "Bea" });
        var aGroupsCopy = await TopicAsync(threads, firstSender: fran.Telegram,
            owned: t => t with { TenantId = "home", Shared = true });

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var anaAccount = await rig.AccountOfAsync(ana.TelegramId);
        var home = franAccount.TenantId;
        (await threads.GetTopicAsync(home, anasTopic.AgentId, anasTopic.ChatId, anasTopic.TopicId)).ShouldBe(anasTopic with
        {
            OwnerId = anaAccount.UserId,
            TenantId = anaAccount.TenantId,
            Shared = true,
            OwnerName = ana.Name
        });
        (await threads.GetTopicAsync(home, guestsTopic.AgentId, guestsTopic.ChatId, guestsTopic.TopicId)).ShouldBe(guestsTopic with
        {
            OwnerId = franAccount.UserId,
            TenantId = franAccount.TenantId,
            Shared = true
        });
        (await threads.GetTopicAsync("home", someonesPrivate.AgentId, someonesPrivate.ChatId, someonesPrivate.TopicId))
            .ShouldBe(someonesPrivate);
        (await threads.GetTopicAsync("home", aGroupsCopy.AgentId, aGroupsCopy.ChatId, aGroupsCopy.TopicId)).ShouldBe(aGroupsCopy);
    }

    // The retired topic-index migration left its once-only marker, a string, under the index prefix,
    // where every index is a space's ordering: prod's dry run died on it.
    [Fact]
    public async Task TheRetiredIndexMigrationsMarker_IsNoSpacesOrdering_AndIsLeftAsItWas()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var db = redis.Connection.GetDatabase();
        await db.StringSetAsync("topics:migrated", "2026-08-13T17:29:06.9846127+00:00");
        try
        {
            var threads = new RedisThreadStateStore(redis.Connection, new RetentionSettings(), TimeProvider.System);
            await TopicAsync(threads, firstSender: ana.WebChat, text: $"marker{_tag}");

            var (dryExit, dryOutput) = await RunAsync(rig, fran, ana, input: null, "--dry-run");
            var (exit, output) = await RunAsync(rig, fran, ana);

            dryExit.ShouldBe(0, dryOutput);
            exit.ShouldBe(0, output);
            (await db.StringGetAsync("topics:migrated")).ToString().ShouldBe("2026-08-13T17:29:06.9846127+00:00");
        }
        finally
        {
            await db.KeyDeleteAsync("topics:migrated");
        }
    }

    // The search index from before households, which had no household to filter on, is gone; another
    // household's topic is nothing this run touches.
    [Fact]
    public async Task ATopic_IsListedAndSearchedInTheHomeHousehold_AndItsConversationStillLeadsToIt()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var db = redis.Connection.GetDatabase();
        var threads = new RedisThreadStateStore(redis.Connection, new RetentionSettings(), TimeProvider.System);
        await BeforeHouseholds.SearchIndexAsync(db);
        var quince = await TopicAsync(threads, firstSender: ana.WebChat, text: $"quince{_tag} jelly");
        var elsewhere = new TopicMetadata(Guid.NewGuid().ToString("N"), Random.Shared.NextInt64(1, long.MaxValue), 1,
            "jonas", $"Topic {_tag}", DateTimeOffset.UtcNow, null, TenantId: $"elsewhere{_tag}", Shared: true);
        await threads.SaveTopicAsync(elsewhere);

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var franSees = new TopicViewer(franAccount.UserId, franAccount.TenantId);
        var held = (await threads.GetTopicByChatIdAndThreadIdAsync(quince.AgentId, quince.ChatId, quince.ThreadId))
            .ShouldNotBeNull();
        held.TenantId.ShouldBe(franAccount.TenantId);
        IReadOnlyList<TopicMetadata> found = [];
        await Eventually.Until(
            async () => (found = (await threads.SearchTopicsAsync("jonas", "default", franSees, $"quince{_tag}", null, 10)).Topics)
                .Count > 0,
            "the moved topic to be indexed");
        found.Select(t => t.TopicId).ShouldBe([quince.TopicId]);
        (await threads.GetTopicPageAsync("jonas", "default", franSees, null, 500)).Topics
            .ShouldContain(t => t.TopicId == quince.TopicId);
        (await db.KeyExistsAsync($"topic:jonas:{quince.ChatId}:{quince.TopicId}")).ShouldBeFalse();
        (await db.KeyExistsAsync($"topicdoc:jonas:{quince.ChatId}:{quince.TopicId}")).ShouldBeFalse();
        ((RedisResult[])(await db.ExecuteAsync("FT._LIST"))!).Select(i => i.ToString()).ShouldNotContain("idx:topics");
        (await threads.GetTopicAsync(elsewhere.TenantId!, "jonas", elsewhere.ChatId, elsewhere.TopicId)).ShouldBe(elsewhere);
    }
}
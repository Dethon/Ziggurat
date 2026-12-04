using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using McpServerSugary.Store;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Integration.Migration;

public partial class HouseholdMigrationCommandTests
{
    [Fact]
    public async Task ThePeople_BecomeAccountsLinkedToTheirTelegramAndEachIsPrintedAPasskeyLink()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var anaAccount = await rig.AccountOfAsync(ana.TelegramId);
        franAccount.TenantId.ShouldBe(anaAccount.TenantId);
        (await rig.MeAsync(franAccount))["roles"]!.AsArray().Select(r => r!.GetValue<string>())
            .ShouldBe(["owner", "operator"], ignoreOrder: true);
        (await rig.MeAsync(anaAccount))["roles"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["member"]);
        output.Split('\n').Count(l => l.Contains($"{rig.Accounts.Address}accounts/enroll/", StringComparison.Ordinal))
            .ShouldBe(2, output);
    }

    // The chat client's retired list held each person's picture, which the file carries over.
    [Fact]
    public async Task APersonsAvatarInTheFile_IsTheirAccountsPicture()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());

        var (exit, output) = await rig.RunAsync(
            new[]
            {
                new { name = fran.Name, telegramId = fran.TelegramId, avatarUrl = (string?)"/avatars/kakera.png" },
                new { name = ana.Name, telegramId = ana.TelegramId, avatarUrl = (string?)null }
            },
            ["--operator", fran.Name, "--owner", fran.Name, "--sugary", ana.Name]);

        exit.ShouldBe(0, output);
        (await rig.MeAsync(await rig.AccountOfAsync(fran.TelegramId)))["avatarUrl"]!.GetValue<string>()
            .ShouldBe("/avatars/kakera.png");
        (await rig.MeAsync(await rig.AccountOfAsync(ana.TelegramId)))["avatarUrl"].ShouldBeNull();
    }

    [Fact]
    public async Task EachPersonsMemoriesFromEveryName_AreOneMemoryUnderTheirAccount_AndTheHouseholdsAreTheOwners()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var memories = Memories();
        await memories.StoreAsync(Memory(fran.Telegram, "Likes game meat", [1, 0, 0, 0]));
        await memories.StoreAsync(Memory(fran.WebChat, "Works on Ziggurat", [0, 1, 0, 0]));
        await memories.StoreAsync(Memory(fran.Voice, "Likes game meat", [1, 0, 0, 0]));
        await memories.StoreAsync(Memory($"Frank-{_tag}", "Plays the cello", [0, 0, 1, 0]));
        await memories.StoreAsync(Memory(ana.WebChat, "Counts carbs", [0, 0, 0, 1]));
        var household = await memories.StoreAsync(Memory("household", $"The cat is called Mus {_tag}", [1, 1, 0, 0]));
        await memories.SaveProfileAsync(new PersonalityProfile
        {
            UserId = fran.Telegram, Summary = "Direct", LastUpdated = DateTimeOffset.UtcNow
        });

        var (exit, output) = await rig.RunAsync(
            new[] { Entry(fran, $"Frank-{_tag}"), Entry(ana) },
            ["--operator", fran.Name, "--owner", fran.Name, "--sugary", ana.Name]);

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        var franContents = (await memories.GetByUserIdAsync(franAccount.UserId)).Select(m => m.Content).ToList();
        franContents.Where(c => !c.StartsWith("The cat", StringComparison.Ordinal))
            .ShouldBe(["Likes game meat", "Works on Ziggurat", "Plays the cello"], ignoreOrder: true);
        franContents.ShouldContain(household.Content);
        var recalled = await memories.SearchAsync(franAccount.UserId, queryEmbedding: [0, 0, 1, 0], limit: 1);
        recalled.Single().Memory.Content.ShouldBe("Plays the cello");
        (await memories.GetByUserIdAsync((await rig.AccountOfAsync(ana.TelegramId)).UserId))
            .Select(m => m.Content).ShouldBe(["Counts carbs"]);
        (await memories.GetProfileAsync(franAccount.UserId))!.Summary.ShouldBe("Direct");
        foreach (var old in new[] { fran.Telegram, fran.WebChat, fran.Voice, $"Frank-{_tag}", ana.WebChat })
        {
            (await memories.GetByUserIdAsync(old)).ShouldBeEmpty();
        }

        (await memories.GetByIdAsync("household", household.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task ARememberedLoginSealedUnderTheMapsName_IsResealedUnderTheAccountAndOpensThere()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var logins = new RedisPersonStateStore(redis.Connection, MigrationRig.StateKey);
        var remembered = new PersonState(
            """{"cookies":[{"name":"sid","value":"abc","domain":".github.com"}],"origins":[]}""",
            [new SiteLogin("github.com", ["github.com"], DateTimeOffset.UnixEpoch, null)]);
        await logins.SaveAsync(fran.Name, remembered);

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var resealed = await logins.LoadAsync((await rig.AccountOfAsync(fran.TelegramId)).UserId);
        resealed.ShouldNotBeNull();
        resealed.StorageState.ShouldBe(remembered.StorageState);
        resealed.Logins.Single().Site.ShouldBe("github.com");
        (await logins.LoadAsync(fran.Name)).ShouldBeNull();
    }

    [Fact]
    public async Task APhoneSubscribedUnderTheChatClientsName_IsTheAccountsPhoneInTheSameSpace()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var push = new RedisPushSubscriptionStore(redis.Connection);
        var phone = new PushSubscriptionDto($"https://push.example/{_tag}", "p256dh", "auth");
        await BeforeHouseholds.PhoneAsync(redis.Connection.GetDatabase(), fran.WebChat, phone, $"kitchen-{_tag}");

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        (await push.GetBySpaceAsync(franAccount.TenantId, $"kitchen-{_tag}")).ShouldBe([(franAccount.UserId, phone)]);
        (await push.GetAllAsync()).ShouldNotContain(s => s.UserId == fran.WebChat);
    }

    // A phone already under its person's account, in a space every household shared, joins the home's.
    [Fact]
    public async Task ASpacesPhones_AreTheHomeHouseholdsSpacesPhones()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var db = redis.Connection.GetDatabase();
        var push = new RedisPushSubscriptionStore(redis.Connection);
        var phone = new PushSubscriptionDto($"https://push.example/space-{_tag}", "p256dh", "auth");
        var elsewhere = new Account($"elsewhere{_tag}", $"laura{_tag}");
        var hers = new PushSubscriptionDto($"https://push.example/elsewhere-{_tag}", "p256dh", "auth");
        await push.SaveAsync(elsewhere, hers, $"porch-{_tag}");

        var (first, _) = await RunAsync(rig, fran, ana);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        await BeforeHouseholds.PhoneAsync(db, franAccount.UserId, phone, $"porch-{_tag}");
        var (exit, output) = await RunAsync(rig, fran, ana);

        first.ShouldBe(0);
        exit.ShouldBe(0, output);
        (await push.GetBySpaceAsync(franAccount.TenantId, $"porch-{_tag}")).ShouldBe([(franAccount.UserId, phone)]);
        (await push.GetBySpaceAsync(elsewhere.TenantId, $"porch-{_tag}")).ShouldBe([(elsewhere.UserId, hers)]);
        (await db.KeyExistsAsync($"push:space:porch-{_tag}")).ShouldBeFalse();
    }

    [Fact]
    public async Task ASpeakerProfile_IsNamedAfterItsPersonsAccount()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        var enrolled = Path.Combine(rig.Voices, fran.Voice);
        Directory.CreateDirectory(enrolled);
        await File.WriteAllBytesAsync(Path.Combine(enrolled, "take-1.wav"), [1, 2, 3]);

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var franId = (await rig.AccountOfAsync(fran.TelegramId)).UserId;
        (await File.ReadAllBytesAsync(Path.Combine(rig.Voices, franId, "take-1.wav"))).ShouldBe([1, 2, 3]);
        Directory.Exists(enrolled).ShouldBeFalse();
    }

    [Fact]
    public async Task TheSugaryLogFromBefore_IsTheNamedPersonsAndItsKitchenTheHouseholds()
    {
        await using var rig = await MigrationRig.StartAsync(redis, Dimension);
        var (fran, ana) = (Fran(), Ana());
        await using (var db = await rig.Sugary.CreateDbContextAsync())
        {
            db.Meals.Add(new Meal
            {
                UserId = Owners.Unassigned, TenantId = Owners.Unassigned, Id = Guid.NewGuid(),
                EatenAt = DateTimeOffset.UtcNow, Carbs = 42
            });
            db.Foods.Add(new Food
            {
                TenantId = Owners.Unassigned, Id = Guid.NewGuid(), Name = "Pan de molde", CarbsPer100g = 46,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var (exit, output) = await RunAsync(rig, fran, ana);

        exit.ShouldBe(0, output);
        var anaAccount = await rig.AccountOfAsync(ana.TelegramId);
        var franAccount = await rig.AccountOfAsync(fran.TelegramId);
        await using var hers = rig.SugaryOf(anaAccount);
        (await hers.Meals.Select(m => m.Carbs).ToListAsync()).ShouldBe([42]);
        await using var his = rig.SugaryOf(franAccount);
        (await his.Meals.CountAsync()).ShouldBe(0);
        (await his.Foods.Select(f => f.Name).ToListAsync()).ShouldBe(["Pan de molde"]);
        // Her log is hers to open: Sugary is on for her, and for nobody else the run made.
        var members = await rig.Accounts.Service<global::Accounts.Members.MemberStore>()
            .ListAsync(anaAccount.TenantId, CancellationToken.None);
        members.Single(m => m.Id == anaAccount.UserId).UsesSugary.ShouldBeTrue();
        members.Single(m => m.Id == franAccount.UserId).UsesSugary.ShouldBeFalse();
    }
}
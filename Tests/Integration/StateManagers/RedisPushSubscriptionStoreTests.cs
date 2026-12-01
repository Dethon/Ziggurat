using System.Reflection;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using Shouldly;
using StackExchange.Redis;
using Tests.Integration.Fixtures;

namespace Tests.Integration.StateManagers;

public sealed class RedisPushSubscriptionStoreTests(RedisFixture fixture)
    : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private readonly RedisPushSubscriptionStore _store = new(fixture.Connection);
    private readonly List<string> _createdUserIds = [];

    // This test's own household, so a space's subscriptions read here are only what it saved.
    private readonly string _home = $"home{Guid.NewGuid():N}";

    private Account As(string userId) => new(_home, userId);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var db = fixture.Connection.GetDatabase();
        foreach (var userId in _createdUserIds)
        {
            // Read endpoints from the user's hash before deleting, to clean up index keys
            var entries = await db.HashGetAllAsync($"push:subs:{userId}");
            foreach (var entry in entries)
            {
                var endpoint = entry.Name.ToString();
                await db.KeyDeleteAsync($"push:ep:{endpoint}");

                // Endpoints can be in multiple space sets — scan and remove from all
                var server = fixture.Connection.GetServer(fixture.Connection.GetEndPoints().First());
                await foreach (var key in server.KeysAsync(pattern: "push:space@*"))
                {
                    await db.SetRemoveAsync(key, endpoint);
                }
            }

            await db.KeyDeleteAsync($"push:subs:{userId}");
        }
    }

    private PushSubscriptionDto CreateSubscription(string endpoint = "https://fcm.googleapis.com/fcm/send/abc123") =>
        new(endpoint, "BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUb...", "tBHItJI5svbpC7sc9d8M2w==");

    // Every phone of theirs, in whichever spaces it was subscribed, once each and with the session it was
    // subscribed on; nobody else's.
    [Fact]
    public async Task GetByPersonAsync_IsEveryPhoneOfTheirsOnceWithItsSession_AndNobodyElses()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var phone = CreateSubscription($"https://push.example/{mine}-phone") with { SessionId = "session-phone" };
        var old = CreateSubscription($"https://push.example/{mine}-old");
        await _store.SaveAsync(As(mine), phone);
        await _store.SaveAsync(As(mine), phone, "kitchen");
        await _store.SaveAsync(As(mine), old, "kitchen");
        await _store.SaveAsync(As(hers), CreateSubscription($"https://push.example/{hers}"));

        (await _store.GetByPersonAsync(mine)).ShouldBe([phone, old], ignoreOrder: true);
        (await _store.GetByPersonAsync($"test-user-{Guid.NewGuid():N}")).ShouldBeEmpty();
    }

    // A browser is whoever last subscribed it. Its last owner's copy may outlive the change (a save
    // cut short between its writes), and names a phone that is no longer theirs.
    [Fact]
    public async Task GetByPersonAsync_APhoneSomebodyElseHasNow_IsTheirsAlone()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var tablet = CreateSubscription($"https://push.example/{mine}-tablet");
        await _store.SaveAsync(As(mine), tablet);
        var db = fixture.Connection.GetDatabase();
        var left = await db.HashGetAsync($"push:subs:{mine}", tablet.Endpoint);

        await _store.SaveAsync(As(hers), tablet);
        await db.HashSetAsync($"push:subs:{mine}", tablet.Endpoint, left);

        (await _store.GetByPersonAsync(mine)).ShouldBeEmpty();
        (await _store.GetByPersonAsync(hers)).ShouldHaveSingleItem().ShouldBe(tablet);
    }

    // Removed as it was read, with its place in every space.
    [Fact]
    public async Task RemoveUnchangedAsync_AsItWasRead_RemovesItFromEverySpace()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(mine);
        var phone = CreateSubscription($"https://push.example/{mine}") with { SessionId = "session" };
        await _store.SaveAsync(As(mine), phone);
        await _store.SaveAsync(As(mine), phone, "kitchen");

        await _store.RemoveUnchangedAsync(mine, (await _store.GetByPersonAsync(mine)).Single());

        (await _store.GetByPersonAsync(mine)).ShouldBeEmpty();
        (await fixture.Connection.GetDatabase().KeyExistsAsync($"push:ep:{phone.Endpoint}")).ShouldBeFalse();
        (await _store.GetBySpaceAsync(_home, "default")).ShouldBeEmpty();
        (await fixture.Connection.GetDatabase().SetMembersAsync(RedisPushSubscriptionStore.SpaceKey(_home, "kitchen"))).ShouldBeEmpty();
    }

    // Subscribed again since it was read, on a newer session, or by somebody else: another phone, and left whole.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoveUnchangedAsync_SubscribedAgainSince_LeavesItWhole(bool bySomebodyElse)
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var now = bySomebodyElse ? $"test-user-{Guid.NewGuid():N}" : mine;
        _createdUserIds.AddRange([mine, now]);
        var phone = CreateSubscription($"https://push.example/{mine}") with { SessionId = "session" };
        await _store.SaveAsync(As(mine), phone);
        var read = (await _store.GetByPersonAsync(mine)).Single();

        var again = phone with { SessionId = bySomebodyElse ? "session" : "a-newer-session" };
        await _store.SaveAsync(As(now), again, "kitchen");
        await _store.RemoveUnchangedAsync(mine, read);

        (await _store.GetByPersonAsync(now)).ShouldBe([again]);
        (await _store.GetBySpaceAsync(_home, "kitchen")).ShouldHaveSingleItem().ShouldBe((now, again));
    }

    // Nor is it removed where it changed once it had been looked at: it is looked at again as it is removed.
    [Fact]
    public async Task RemoveUnchangedAsync_SubscribedAgainAsItIsRemoved_LeavesItWhole()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(mine);
        var phone = CreateSubscription($"https://push.example/{mine}") with { SessionId = "session" };
        var again = phone with { SessionId = "a-newer-session" };
        await _store.SaveAsync(As(mine), phone);
        var removing = new RedisPushSubscriptionStore(
            BeforeItWrites.On(fixture.Connection, () => _store.SaveAsync(As(mine), again, "kitchen")));

        await removing.RemoveUnchangedAsync(mine, phone);

        (await _store.GetByPersonAsync(mine)).ShouldBe([again]);
        (await _store.GetBySpaceAsync(_home, "kitchen")).ShouldHaveSingleItem().ShouldBe((mine, again));
    }

    // A last owner's copy that outlived a save cut short is as it was read, and the phone is not theirs.
    [Fact]
    public async Task RemoveUnchangedAsync_ACopyOfAPhoneSomebodyElseHasNow_LeavesTheirs()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var tablet = CreateSubscription($"https://push.example/{mine}-tablet") with { SessionId = "session" };
        await _store.SaveAsync(As(mine), tablet);
        var db = fixture.Connection.GetDatabase();
        var left = await db.HashGetAsync($"push:subs:{mine}", tablet.Endpoint);
        await _store.SaveAsync(As(hers), tablet);
        await db.HashSetAsync($"push:subs:{mine}", tablet.Endpoint, left);

        await _store.RemoveUnchangedAsync(mine, tablet);

        (await _store.GetByPersonAsync(hers)).ShouldBe([tablet]);
        (await _store.GetBySpaceAsync(_home, "default")).ShouldHaveSingleItem().ShouldBe((hers, tablet));
    }

    // Turned off as somebody else signs in on that browser: theirs now, and whole.
    [Fact]
    public async Task RemoveAsync_SomebodyElsesAsItIsRemoved_LeavesTheirs()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var tablet = CreateSubscription($"https://push.example/{mine}-tablet");
        await _store.SaveAsync(As(mine), tablet);
        var removing = new RedisPushSubscriptionStore(
            BeforeItWrites.On(fixture.Connection, () => _store.SaveAsync(As(hers), tablet, "kitchen")));

        await removing.RemoveAsync(mine, tablet.Endpoint);

        (await _store.GetByPersonAsync(mine)).ShouldBeEmpty();
        (await _store.GetByPersonAsync(hers)).ShouldBe([tablet]);
        (await _store.GetBySpaceAsync(_home, "kitchen")).ShouldHaveSingleItem().ShouldBe((hers, tablet));
    }

    // Nor does one who no longer has it take away their own, where it is theirs again as their old copy goes.
    [Fact]
    public async Task RemoveAsync_TheirsAgainAsTheirOldCopyGoes_LeavesItWhole()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(mine);
        var phone = CreateSubscription($"https://push.example/{mine}");
        var removing = new RedisPushSubscriptionStore(
            BeforeItWrites.On(fixture.Connection, () => _store.SaveAsync(As(mine), phone)));

        await removing.RemoveAsync(mine, phone.Endpoint);

        (await _store.GetByPersonAsync(mine)).ShouldBe([phone]);
    }

    // A space lists an endpoint nobody has, or whose owner kept nothing of it, until it is read and cleaned
    // up. Subscribed as it is, it is somebody's, and stays.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetBySpaceAsync_AStaleEntrySubscribedAgainAsItIsCleanedUp_LeavesItWhole(bool ownerKept)
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(mine);
        var phone = CreateSubscription($"https://push.example/{mine}");
        await _store.SaveAsync(As(mine), phone);
        var db = fixture.Connection.GetDatabase();
        await db.HashDeleteAsync($"push:subs:{mine}", phone.Endpoint);
        if (!ownerKept)
        {
            await db.KeyDeleteAsync($"push:ep:{phone.Endpoint}");
        }

        var reading = new RedisPushSubscriptionStore(
            BeforeItWrites.On(fixture.Connection, () => _store.SaveAsync(As(mine), phone)));
        await reading.GetBySpaceAsync(_home, "default");

        (await _store.GetByPersonAsync(mine)).ShouldBe([phone]);
        (await _store.GetBySpaceAsync(_home, "default")).ShouldHaveSingleItem().ShouldBe((mine, phone));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetBySpaceAsync_AStaleEntry_IsCleanedUp(bool ownerKept)
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(mine);
        var phone = CreateSubscription($"https://push.example/{mine}");
        await _store.SaveAsync(As(mine), phone);
        var db = fixture.Connection.GetDatabase();
        await db.HashDeleteAsync($"push:subs:{mine}", phone.Endpoint);
        if (!ownerKept)
        {
            await db.KeyDeleteAsync($"push:ep:{phone.Endpoint}");
        }

        (await _store.GetBySpaceAsync(_home, "default")).ShouldBeEmpty();

        (await db.KeyExistsAsync($"push:ep:{phone.Endpoint}")).ShouldBeFalse();
        (await db.SetMembersAsync(RedisPushSubscriptionStore.SpaceKey(_home, "default"))).ShouldBeEmpty();
    }

    // WebChat replaces its phone's address each time it opens. Whoever reads a space it is moving in meanwhile
    // cleans up what is stale there, and never the phone on its way.
    [Fact]
    public async Task SaveAsync_ASpaceReadAsItsPhoneIsReplaced_KeepsThePhoneInEverySpace()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(mine);
        var old = CreateSubscription($"https://push.example/{mine}-old");
        var now = CreateSubscription($"https://push.example/{mine}-now");
        await _store.SaveAsync(As(mine), old, "kitchen");
        await _store.SaveAsync(As(mine), old);
        var saving = new RedisPushSubscriptionStore(
            BeforeItWrites.On(fixture.Connection, () => Task.WhenAll(
                _store.GetBySpaceAsync(_home, "kitchen"), _store.GetBySpaceAsync(_home, "default"))));

        // In a space of its own: one it saves into is joined last, whatever was lost of it on the way.
        await saving.SaveAsync(As(mine), now, "hall", replacingEndpoint: old.Endpoint);

        (await _store.GetBySpaceAsync(_home, "hall")).ShouldBe([(mine, now)]);
        (await _store.GetBySpaceAsync(_home, "kitchen")).ShouldBe([(mine, now)]);
        (await _store.GetBySpaceAsync(_home, "default")).ShouldBe([(mine, now)]);
    }

    // Nor is an address taken from somebody who signed in on it as it was to be replaced.
    [Fact]
    public async Task SaveAsync_TheReplacedIsSomebodyElsesAsItIsSaved_LeavesTheirs()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var old = CreateSubscription($"https://push.example/{mine}-old");
        var now = CreateSubscription($"https://push.example/{mine}-now");
        await _store.SaveAsync(As(mine), old);
        var saving = new RedisPushSubscriptionStore(
            BeforeItWrites.On(fixture.Connection, () => _store.SaveAsync(As(hers), old, "kitchen")));

        await saving.SaveAsync(As(mine), now, "hall", replacingEndpoint: old.Endpoint);

        (await _store.GetBySpaceAsync(_home, "kitchen")).ShouldBe([(hers, old)]);
        (await _store.GetByPersonAsync(hers)).ShouldBe([old]);
        (await _store.GetBySpaceAsync(_home, "hall")).ShouldBe([(mine, now)]);
    }

    // Two people sign in on one browser at once: it is the last one's whole, and nothing of it the other's.
    [Fact]
    public async Task SaveAsync_SomebodyElsesAsItIsSaved_IsTheLastOnesAlone()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var tablet = CreateSubscription($"https://push.example/{mine}-tablet");
        var saving = new RedisPushSubscriptionStore(BeforeItWrites.On(
            fixture.Connection, () => _store.SaveAsync(As(hers), tablet, "kitchen"), nameof(IDatabase.HashSetAsync)));

        await saving.SaveAsync(As(mine), tablet);

        (await _store.GetBySpaceAsync(_home, "default")).ShouldBe([(mine, tablet)]);
        (await fixture.Connection.GetDatabase().SetMembersAsync(RedisPushSubscriptionStore.SpaceKey(_home, "kitchen"))).ShouldBeEmpty();
        (await fixture.Connection.GetDatabase().HashExistsAsync($"push:subs:{hers}", tablet.Endpoint)).ShouldBeFalse();
    }

    // Turned off as it is first turned on: all of it is there, or none of it.
    [Fact]
    public async Task SaveAsync_TurnedOffAsItIsSaved_IsWhole()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(mine);
        var phone = CreateSubscription($"https://push.example/{mine}");
        var saving = new RedisPushSubscriptionStore(BeforeItWrites.On(
            fixture.Connection, () => _store.RemoveAsync(mine, phone.Endpoint), nameof(IDatabase.StringSetAsync)));

        await saving.SaveAsync(As(mine), phone);

        (await _store.GetBySpaceAsync(_home, "default")).ShouldBe([(mine, phone)]);
        (await _store.GetByPersonAsync(mine)).ShouldBe([phone]);
    }

    // A phone is its owner's to unsubscribe: somebody naming another person's endpoint — a page of
    // theirs that once had it, a shared tablet — takes nothing of theirs away.
    [Fact]
    public async Task RemoveAsync_SomebodyElsesEndpoint_LeavesItSubscribed()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var herPhone = CreateSubscription($"https://push.example/{hers}");
        await _store.SaveAsync(As(hers), herPhone);

        await _store.RemoveAsync(mine, herPhone.Endpoint);

        (await _store.GetBySpaceAsync(_home, "default")).Select(s => s.UserId).ShouldBe([hers]);
    }

    // A replacement moves the caller's own old phone to its new endpoint. Named with somebody else's
    // old endpoint — another household's above all — it moves nothing: the new phone joins only the
    // caller's own space, never the spaces the other phone was in.
    [Fact]
    public async Task SaveAsync_ReplacingSomebodyElsesEndpoint_JoinsNoneOfTheirSpaces()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var elsewhere = $"elsewhere{Guid.NewGuid():N}";
        var herPhone = CreateSubscription($"https://push.example/{hers}");
        var myPhone = CreateSubscription($"https://push.example/{mine}");
        await _store.SaveAsync(new Account(elsewhere, hers), herPhone, "kitchen");

        await _store.SaveAsync(As(mine), myPhone, "default", replacingEndpoint: herPhone.Endpoint);

        (await _store.GetBySpaceAsync(elsewhere, "kitchen")).Select(s => s.UserId).ShouldBe([hers]);
        (await _store.GetBySpaceAsync(_home, "default")).Select(s => s.UserId).ShouldBe([mine]);
    }

    // A space is a household's room, and two households may both have one called "default": a push to
    // one household's space never reaches the other's phones.
    [Fact]
    public async Task GetBySpaceAsync_TheSameSpaceInAnotherHousehold_IsNotListed()
    {
        var mine = $"test-user-{Guid.NewGuid():N}";
        var hers = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([mine, hers]);
        var elsewhere = $"elsewhere{Guid.NewGuid():N}";
        var myPhone = CreateSubscription($"https://push.example/{mine}");
        var herPhone = CreateSubscription($"https://push.example/{hers}");

        await _store.SaveAsync(As(mine), myPhone);
        await _store.SaveAsync(new Account(elsewhere, hers), herPhone);

        (await _store.GetBySpaceAsync(_home, "default")).ShouldBe([(mine, myPhone)]);
        (await _store.GetBySpaceAsync(elsewhere, "default")).ShouldBe([(hers, herPhone)]);
    }

    [Fact]
    public async Task SaveAsync_SameEndpoint_OverwritesPrevious()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);
        var sub1 = new PushSubscriptionDto("https://fcm.googleapis.com/fcm/send/same", "key1", "auth1");
        var sub2 = new PushSubscriptionDto("https://fcm.googleapis.com/fcm/send/same", "key2", "auth2");

        await _store.SaveAsync(As(userId), sub1);
        await _store.SaveAsync(As(userId), sub2);

        var all = await _store.GetAllAsync();
        var userSubs = all.Where(x => x.UserId == userId).ToList();
        userSubs.Count.ShouldBe(1);
        userSubs[0].Subscription.P256dh.ShouldBe("key2");
    }

    [Fact]
    public async Task RemoveAsync_NonExistentSubscription_DoesNotThrow()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);

        await Should.NotThrowAsync(() => _store.RemoveAsync(userId, "https://nonexistent.example.com"));
    }

    [Fact]
    public async Task GetAllAsync_MultipleUsers_ReturnsAll()
    {
        var userId1 = $"test-user-{Guid.NewGuid():N}";
        var userId2 = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId1);
        _createdUserIds.Add(userId2);

        await _store.SaveAsync(As(userId1), CreateSubscription("https://fcm.googleapis.com/fcm/send/u1d1"));
        await _store.SaveAsync(As(userId2), CreateSubscription("https://fcm.googleapis.com/fcm/send/u2d1"));

        var all = await _store.GetAllAsync();
        all.ShouldContain(x => x.UserId == userId1);
        all.ShouldContain(x => x.UserId == userId2);
    }

    [Fact]
    public async Task GetBySpaceAsync_FiltersSubscriptionsBySpace()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);
        var sub1 = new PushSubscriptionDto("https://fcm.googleapis.com/fcm/send/space-a", "k1", "a1");
        var sub2 = new PushSubscriptionDto("https://fcm.googleapis.com/fcm/send/space-b", "k2", "a2");

        await _store.SaveAsync(As(userId), sub1, "space-a");
        await _store.SaveAsync(As(userId), sub2, "space-b");

        var spaceASubs = await _store.GetBySpaceAsync(_home, "space-a");
        spaceASubs.ShouldContain(x => x.Subscription.Endpoint == sub1.Endpoint);
        spaceASubs.ShouldNotContain(x => x.Subscription.Endpoint == sub2.Endpoint);
    }

    [Fact]
    public async Task GetBySpaceAsync_DefaultSpace_IncludesSubscriptionsWithoutExplicitSpace()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);
        var sub = new PushSubscriptionDto("https://fcm.googleapis.com/fcm/send/default-space", "k1", "a1");

        await _store.SaveAsync(As(userId), sub);

        var defaultSubs = await _store.GetBySpaceAsync(_home, "default");
        defaultSubs.ShouldContain(x => x.Subscription.Endpoint == sub.Endpoint);
    }

    [Fact]
    public async Task SaveAsync_EndpointTransferToNewUser_PreservesNewSpaceSet()
    {
        var userA = $"test-user-{Guid.NewGuid():N}";
        var userB = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userA);
        _createdUserIds.Add(userB);
        var endpoint = "https://fcm.googleapis.com/fcm/send/transfer-space";
        var sub = new PushSubscriptionDto(endpoint, "k1", "a1");

        await _store.SaveAsync(As(userA), sub, "space-old");

        await _store.SaveAsync(As(userB), sub, "space-new");

        var newSpaceSubs = await _store.GetBySpaceAsync(_home, "space-new");
        newSpaceSubs.ShouldContain(x => x.Subscription.Endpoint == endpoint);
        newSpaceSubs.First(x => x.Subscription.Endpoint == endpoint).UserId.ShouldBe(userB);
    }

    // A browser signed in as somebody of another household now is theirs: the spaces it was in under
    // its last owner no longer list it, or a push to their household's space would reach the new one's.
    [Fact]
    public async Task SaveAsync_AnEndpointNowSomebodyOfAnotherHouseholds_LeavesTheOldHouseholdsSpaces()
    {
        var userA = $"test-user-{Guid.NewGuid():N}";
        var userB = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.AddRange([userA, userB]);
        var elsewhere = $"elsewhere{Guid.NewGuid():N}";
        var phone = CreateSubscription($"https://push.example/moved-{userA}");

        await _store.SaveAsync(As(userA), phone);
        await _store.SaveAsync(new Account(elsewhere, userB), phone);

        (await _store.GetBySpaceAsync(_home, "default")).ShouldBeEmpty();
        (await _store.GetBySpaceAsync(elsewhere, "default")).ShouldBe([(userB, phone)]);
    }

    [Fact]
    public async Task SaveAsync_SameEndpointDifferentSpaces_AccumulatesInBothSpaceSets()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);
        var endpoint = "https://fcm.googleapis.com/fcm/send/multi-space";
        var sub = new PushSubscriptionDto(endpoint, "k1", "a1");

        await _store.SaveAsync(As(userId), sub, "space-a");
        await _store.SaveAsync(As(userId), sub, "space-b");

        var spaceASubs = await _store.GetBySpaceAsync(_home, "space-a");
        spaceASubs.ShouldContain(x => x.Subscription.Endpoint == endpoint,
            "Endpoint should remain in space-a after saving to space-b");

        var spaceBSubs = await _store.GetBySpaceAsync(_home, "space-b");
        spaceBSubs.ShouldContain(x => x.Subscription.Endpoint == endpoint,
            "Endpoint should be added to space-b");
    }

    [Fact]
    public async Task SaveAsync_WithReplacingEndpoint_TransfersSpaceMemberships()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);
        var oldEndpoint = "https://fcm.googleapis.com/fcm/send/old-ep";
        var newEndpoint = "https://fcm.googleapis.com/fcm/send/new-ep";
        var oldSub = new PushSubscriptionDto(oldEndpoint, "k1", "a1");
        var newSub = new PushSubscriptionDto(newEndpoint, "k2", "a2");

        // Device visits default then x with old endpoint
        await _store.SaveAsync(As(userId), oldSub);
        await _store.SaveAsync(As(userId), oldSub, "x");

        await _store.SaveAsync(As(userId), newSub, "x", replacingEndpoint: oldEndpoint);

        var defaultSubs = await _store.GetBySpaceAsync(_home, "default");
        defaultSubs.ShouldContain(x => x.Subscription.Endpoint == newEndpoint,
            "New endpoint should inherit default space membership from old endpoint");

        var xSubs = await _store.GetBySpaceAsync(_home, "x");
        xSubs.ShouldContain(x => x.Subscription.Endpoint == newEndpoint);

        defaultSubs.ShouldNotContain(x => x.Subscription.Endpoint == oldEndpoint);
        xSubs.ShouldNotContain(x => x.Subscription.Endpoint == oldEndpoint);
    }

    [Fact]
    public async Task SaveAsync_WithReplacingEndpoint_CleansUpOldHashAndIndex()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);
        var oldEndpoint = "https://fcm.googleapis.com/fcm/send/old-cleanup";
        var newEndpoint = "https://fcm.googleapis.com/fcm/send/new-cleanup";
        var oldSub = new PushSubscriptionDto(oldEndpoint, "k1", "a1");
        var newSub = new PushSubscriptionDto(newEndpoint, "k2", "a2");

        await _store.SaveAsync(As(userId), oldSub);
        await _store.SaveAsync(As(userId), newSub, replacingEndpoint: oldEndpoint);

        var all = await _store.GetAllAsync();
        all.ShouldNotContain(x => x.Subscription.Endpoint == oldEndpoint);

        var match = all.First(x => x.UserId == userId);
        match.Subscription.Endpoint.ShouldBe(newEndpoint);
        match.Subscription.P256dh.ShouldBe("k2");
        match.Subscription.Auth.ShouldBe("a2");

        var db = fixture.Connection.GetDatabase();
        var oldIndex = await db.StringGetAsync($"push:ep:{oldEndpoint}");
        oldIndex.HasValue.ShouldBeFalse("Old endpoint index should be cleaned up");
    }

    [Fact]
    public async Task RemoveAsync_CleansUpSpaceSets()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);
        var endpoint = "https://fcm.googleapis.com/fcm/send/remove-space-cleanup";
        var sub = new PushSubscriptionDto(endpoint, "k1", "a1");

        await _store.SaveAsync(As(userId), sub, "space-a");
        await _store.SaveAsync(As(userId), sub, "space-b");

        await _store.RemoveAsync(userId, endpoint);

        // Verify at Redis level — space sets must not contain the endpoint
        var db = fixture.Connection.GetDatabase();
        (await db.SetContainsAsync($"push:space@{_home}:space-a", endpoint)).ShouldBeFalse(
            "Endpoint should be removed from space-a set after RemoveAsync");
        (await db.SetContainsAsync($"push:space@{_home}:space-b", endpoint)).ShouldBeFalse(
            "Endpoint should be removed from space-b set after RemoveAsync");
    }

    [Fact]
    public async Task RemoveAsync_OnlyRemovesTargetEndpoint_LeavesOthersIntact()
    {
        var userId = $"test-user-{Guid.NewGuid():N}";
        _createdUserIds.Add(userId);
        var sub1 = new PushSubscriptionDto("https://fcm.googleapis.com/fcm/send/keep", "k1", "a1");
        var sub2 = new PushSubscriptionDto("https://fcm.googleapis.com/fcm/send/remove", "k2", "a2");

        await _store.SaveAsync(As(userId), sub1);
        await _store.SaveAsync(As(userId), sub2);
        await _store.RemoveAsync(userId, sub2.Endpoint);

        var all = await _store.GetAllAsync();
        var userSubs = all.Where(x => x.UserId == userId).ToList();
        userSubs.Count.ShouldBe(1);
        userSubs[0].Subscription.Endpoint.ShouldBe(sub1.Endpoint);
        userSubs[0].Subscription.P256dh.ShouldBe("k1");
        userSubs[0].Subscription.Auth.ShouldBe("a1");
    }

    // The real connection, but for something that happens once, just before it first changes anything, or
    // before its transaction or the one write named, whichever comes first.
    private class BeforeItWrites : DispatchProxy
    {
        private static readonly string[] _writes =
        [
            nameof(IDatabase.CreateTransaction), nameof(IDatabase.SetRemoveAsync), nameof(IDatabase.KeyDeleteAsync),
            nameof(IDatabase.HashDeleteAsync)
        ];

        private object _real = null!;
        private Func<Task> _happens = null!;
        private IReadOnlyList<string> _before = null!;

        public static IConnectionMultiplexer On(IConnectionMultiplexer redis, Func<Task> happens, string? write = null)
        {
            Func<Task>? once = happens;
            return Over(
                redis, () => Interlocked.Exchange(ref once, null)?.Invoke() ?? Task.CompletedTask,
                write is null ? _writes : [write, nameof(IDatabase.CreateTransaction)]);
        }

        private static T Over<T>(T real, Func<Task> happens, IReadOnlyList<string> before) where T : class
        {
            var over = Create<T, BeforeItWrites>();
            ((BeforeItWrites)(object)over)._real = real;
            ((BeforeItWrites)(object)over)._happens = happens;
            ((BeforeItWrites)(object)over)._before = before;
            return over;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (_before.Contains(method!.Name))
            {
                _happens().GetAwaiter().GetResult();
            }

            var answer = method.Invoke(_real, args);
            return method.ReturnType == typeof(IDatabase) ? Over((IDatabase)answer!, _happens, _before) : answer;
        }
    }
}
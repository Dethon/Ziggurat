using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// A person's phones under `push:subs:{userId}` and each endpoint's owner under `push:ep:{endpoint}`,
// both per person; a household's space under `push:space@{tenantId}:{slug}`. The '@' keeps the space
// sets apart from the shape before households (`push:space:{slug}`), so the household migration's
// pattern for what is still unmoved can never match a household's.
public sealed class RedisPushSubscriptionStore(IConnectionMultiplexer redis) : IPushSubscriptionStore
{
    private const string KeyPrefix = "push:subs:";
    private const string EndpointPrefix = "push:ep:";
    private const string SpacePrefix = "push:space@";

    public static string SpaceKey(string tenantId, string spaceSlug) => $"{SpacePrefix}{tenantId}:{spaceSlug}";

    public async Task SaveAsync(Account person, PushSubscriptionDto subscription, string spaceSlug = "default",
        string? replacingEndpoint = null, CancellationToken ct = default)
    {
        // Tried again on whatever somebody changed meanwhile.
        while (!await TrySaveAsync(person, subscription, spaceSlug, replacingEndpoint, ct))
        {
            ct.ThrowIfCancellationRequested();
        }
    }

    // In one step, and only if whose each endpoint is has not changed since it was read. Whoever reads a
    // space, or removes a phone, finds all of it or none: half of it looked like a stale entry, and was
    // cleaned up as one.
    private async Task<bool> TrySaveAsync(
        Account person, PushSubscriptionDto subscription, string spaceSlug, string? replacingEndpoint, CancellationToken ct)
    {
        var userId = person.UserId;
        var db = redis.GetDatabase();
        var endpoint = subscription.Endpoint;
        var ownerKey = $"{EndpointPrefix}{endpoint}";
        var previousOwner = await db.StringGetAsync(ownerKey);
        var spaces = await SpaceKeysAsync().ToListAsync(ct);

        // Only the caller's own old phone is moved: another person's endpoint named here would carry
        // this phone into their spaces, another household's included.
        var replaced = replacingEndpoint is not null && replacingEndpoint != endpoint
                       && await IsOwnedByAsync(db, replacingEndpoint, userId)
            ? replacingEndpoint
            : null;
        var replacedSpaces = replaced is null
            ? []
            : await spaces.ToAsyncEnumerable()
                .Where(async (space, _) => await db.SetContainsAsync(space, replaced))
                .ToListAsync(ct);

        var save = db.CreateTransaction();
        save.AddCondition(previousOwner.HasValue
            ? Condition.StringEqual(ownerKey, previousOwner)
            : Condition.KeyNotExists(ownerKey));
        if (previousOwner.HasValue && previousOwner != userId)
        {
            _ = save.HashDeleteAsync($"{KeyPrefix}{previousOwner}", endpoint);

            // The spaces it was in were its last owner's household's, which may not be this one's:
            // left there, a push to that household's space would reach this person's phone.
            spaces.ForEach(space => _ = save.SetRemoveAsync(space, endpoint));
        }

        if (replaced is not null)
        {
            save.AddCondition(Condition.StringEqual($"{EndpointPrefix}{replaced}", userId));
            replacedSpaces.ForEach(space =>
            {
                _ = save.SetAddAsync(space, endpoint);
                _ = save.SetRemoveAsync(space, replaced);
            });
            _ = save.HashDeleteAsync($"{KeyPrefix}{userId}", replaced);
            _ = save.KeyDeleteAsync($"{EndpointPrefix}{replaced}");
        }

        _ = save.HashSetAsync($"{KeyPrefix}{userId}", endpoint, JsonSerializer.Serialize(
            new { subscription.P256dh, subscription.Auth, SpaceSlug = spaceSlug, subscription.SessionId }));
        _ = save.StringSetAsync(ownerKey, userId);
        _ = save.SetAddAsync(SpaceKey(person.TenantId, spaceSlug), endpoint);
        return await save.ExecuteAsync();
    }

    private static async Task<bool> IsOwnedByAsync(IDatabase db, string endpoint, string userId) =>
        await db.StringGetAsync($"{EndpointPrefix}{endpoint}") is { HasValue: true } owner && owner.ToString() == userId;

    // A person unsubscribes their own phone alone: another's endpoint named here is left as it is, and only a
    // copy that outlived their having it goes. Each is settled as it is removed: a phone somebody signs in on
    // meanwhile is theirs, and left whole.
    public async Task RemoveAsync(string userId, string endpoint, CancellationToken ct = default)
    {
        var db = redis.GetDatabase();
        if (await IsOwnedByAsync(db, endpoint, userId))
        {
            await RemoveWholeAsync(db, userId, endpoint, [], ct);
            return;
        }

        var removal = db.CreateTransaction();
        removal.AddCondition(Condition.StringNotEqual($"{EndpointPrefix}{endpoint}", userId));
        _ = removal.HashDeleteAsync($"{KeyPrefix}{userId}", endpoint);
        await removal.ExecuteAsync();
    }

    // Only if the phone is still theirs and as it was read: subscribed again since, on a newer session or by
    // somebody else, it is another and left whole.
    public async Task RemoveUnchangedAsync(string userId, PushSubscriptionDto read, CancellationToken ct = default)
    {
        var db = redis.GetDatabase();
        var kept = await db.HashGetAsync($"{KeyPrefix}{userId}", read.Endpoint);
        if (kept.HasValue && Kept(read.Endpoint, kept) == read)
        {
            await RemoveWholeAsync(
                db, userId, read.Endpoint, [Condition.HashEqual($"{KeyPrefix}{userId}", read.Endpoint, kept)], ct);
        }
    }

    // In one step, and only if it is still theirs. Its spaces are found before and leave with it. One it joins
    // in between, where that changed nothing the conditions ask of it, forgets it when it is next read.
    private async Task RemoveWholeAsync(
        IDatabase db, string userId, string endpoint, IReadOnlyList<Condition> conditions, CancellationToken ct)
    {
        var owner = $"{EndpointPrefix}{endpoint}";
        var spaces = await SpaceKeysAsync().ToListAsync(ct);
        var removal = db.CreateTransaction();
        conditions.Append(Condition.StringEqual(owner, userId)).ToList()
            .ForEach(condition => removal.AddCondition(condition));
        _ = removal.HashDeleteAsync($"{KeyPrefix}{userId}", endpoint);
        _ = removal.KeyDeleteAsync(owner);
        spaces.ForEach(space => _ = removal.SetRemoveAsync(space, endpoint));
        await removal.ExecuteAsync();
    }

    private async IAsyncEnumerable<RedisKey> SpaceKeysAsync()
    {
        foreach (var endpoint in redis.GetEndPoints())
        {
            await foreach (var key in redis.GetServer(endpoint).KeysAsync(pattern: $"{SpacePrefix}*"))
            {
                yield return key;
            }
        }
    }

    public async Task<IReadOnlyList<(string UserId, PushSubscriptionDto Subscription)>> GetAllAsync(
        CancellationToken ct = default)
    {
        // SCAN-based — only used in tests, not a hot path
        var db = redis.GetDatabase();
        var results = new List<(string, PushSubscriptionDto)>();

        await foreach (var key in ScanKeysAsync())
        {
            ct.ThrowIfCancellationRequested();

            var userId = key.ToString()[KeyPrefix.Length..];
            var entries = await db.HashGetAllAsync(key);

            results.AddRange(entries.Select(entry =>
            {
                return (userId, Kept(entry.Name!, entry.Value));
            }));
        }

        return results;
    }

    // Read and never repaired: an entry whose endpoint is somebody else's now is passed over.
    public async Task<IReadOnlyList<PushSubscriptionDto>> GetByPersonAsync(string userId, CancellationToken ct = default)
    {
        var db = redis.GetDatabase();
        var kept = await db.HashGetAllAsync($"{KeyPrefix}{userId}");
        ct.ThrowIfCancellationRequested();
        var owned = await Task.WhenAll(kept.Select(entry => IsOwnedByAsync(db, entry.Name.ToString(), userId)));
        return [.. kept.Zip(owned).Where(read => read.Second).Select(read => Kept(read.First.Name!, read.First.Value))];
    }

    private static PushSubscriptionDto Kept(string endpoint, RedisValue value)
    {
        var data = JsonSerializer.Deserialize<JsonElement>(value.ToString());
        return new PushSubscriptionDto(endpoint, data.GetProperty("P256dh").GetString()!, data.GetProperty("Auth").GetString()!)
        {
            SessionId = data.TryGetProperty("SessionId", out var session) && session.ValueKind == JsonValueKind.String
                ? session.GetString()
                : null
        };
    }

    public async Task<IReadOnlyList<(string UserId, PushSubscriptionDto Subscription)>> GetBySpaceAsync(
        string tenantId, string spaceSlug, CancellationToken ct = default)
    {
        var db = redis.GetDatabase();
        var space = SpaceKey(tenantId, spaceSlug);
        var endpoints = await db.SetMembersAsync(space);
        var results = new List<(string, PushSubscriptionDto)>();

        foreach (var endpointValue in endpoints)
        {
            ct.ThrowIfCancellationRequested();

            var endpoint = endpointValue.ToString();
            var userId = await db.StringGetAsync($"{EndpointPrefix}{endpoint}");
            if (!userId.HasValue)
            {
                await ForgetStaleAsync(db, space, endpoint, null);
                continue;
            }

            var hashValue = await db.HashGetAsync($"{KeyPrefix}{userId}", endpoint);
            if (!hashValue.HasValue)
            {
                await ForgetStaleAsync(db, space, endpoint, userId);
                continue;
            }

            results.Add((userId.ToString(), Kept(endpoint, hashValue)));
        }

        return results;
    }

    // An endpoint a space lists that nobody has, or whose owner kept nothing of it, and only while that is so:
    // one subscribed since it was read is somebody's.
    private static async Task ForgetStaleAsync(IDatabase db, RedisKey space, string endpoint, RedisValue? owner)
    {
        var ownerKey = $"{EndpointPrefix}{endpoint}";
        var removal = db.CreateTransaction();
        if (owner is { } named)
        {
            removal.AddCondition(Condition.StringEqual(ownerKey, named));
            removal.AddCondition(Condition.HashNotExists($"{KeyPrefix}{named}", endpoint));
            _ = removal.KeyDeleteAsync(ownerKey);
        }
        else
        {
            removal.AddCondition(Condition.KeyNotExists(ownerKey));
        }

        _ = removal.SetRemoveAsync(space, endpoint);
        await removal.ExecuteAsync();
    }

    private async IAsyncEnumerable<RedisKey> ScanKeysAsync()
    {
        foreach (var endpoint in redis.GetEndPoints())
        {
            var server = redis.GetServer(endpoint);
            await foreach (var key in server.KeysAsync(pattern: $"{KeyPrefix}*"))
            {
                yield return key;
            }
        }
    }
}
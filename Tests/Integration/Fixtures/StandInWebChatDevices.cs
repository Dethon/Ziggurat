using System.Buffers.Text;
using System.Security.Cryptography;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using StackExchange.Redis;

namespace Tests.Integration.Fixtures;

// WebChat's devices as its hub keeps them in Redis (RedisPushSubscriptionStore, with tests of its own): a
// phone is whoever last turned WebChat's notifications on there, and only they remove it.
public sealed class StandInWebChatDevices : IPushSubscriptionStore
{
    // As a browser makes them, or the shipped sender encrypts nothing and dials nobody.
    private static readonly string _point = Point();
    private static readonly string _secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string UserId, PushSubscriptionDto Device)> _kept = new(StringComparer.Ordinal);

    // Every call fails as it does while Redis cannot be reached.
    public volatile bool Down;

    public IReadOnlyList<string> Of(Account person)
    {
        lock (_gate)
        {
            return [.. _kept.Values.Where(kept => kept.UserId == person.UserId).Select(kept => kept.Device.Endpoint)];
        }
    }

    public void Add(Account person, string endpoint, string? sessionId)
    {
        lock (_gate)
        {
            _kept[endpoint] = (person.UserId, new PushSubscriptionDto(endpoint, _point, _secret) { SessionId = sessionId });
        }
    }

    public Task SaveAsync(Account person, PushSubscriptionDto subscription, string spaceSlug = "default",
        string? replacingEndpoint = null, CancellationToken ct = default) =>
        throw new NotSupportedException("a device is WebChat's to add");

    public Task RemoveAsync(string userId, string endpoint, CancellationToken ct = default)
    {
        Reach();
        lock (_gate)
        {
            if (_kept.TryGetValue(endpoint, out var kept) && kept.UserId == userId)
            {
                _kept.Remove(endpoint);
            }
        }

        return Task.CompletedTask;
    }

    public Task RemoveUnchangedAsync(string userId, PushSubscriptionDto read, CancellationToken ct = default)
    {
        Reach();
        lock (_gate)
        {
            if (_kept.TryGetValue(read.Endpoint, out var kept) && kept == (userId, read))
            {
                _kept.Remove(read.Endpoint);
            }
        }

        return Task.CompletedTask;
    }

    public Task RemoveByEndpointAsync(string endpoint, CancellationToken ct = default) =>
        throw new NotSupportedException("a device is removed only as its person's");

    public Task<IReadOnlyList<PushSubscriptionDto>> GetByPersonAsync(string userId, CancellationToken ct = default)
    {
        Reach();
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<PushSubscriptionDto>>(
                [.. _kept.Values.Where(kept => kept.UserId == userId).Select(kept => kept.Device)]);
        }
    }

    public Task<IReadOnlyList<(string UserId, PushSubscriptionDto Subscription)>> GetAllAsync(CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<(string UserId, PushSubscriptionDto Subscription)>> GetBySpaceAsync(
        string tenantId, string spaceSlug, CancellationToken ct = default) =>
        throw new NotSupportedException("an app's notifications go to a person, never a space");

    private static string Point()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var point = key.ExportParameters(false).Q;
        return Base64Url.EncodeToString([0x04, .. point.X!, .. point.Y!]);
    }

    private void Reach()
    {
        if (Down)
        {
            throw new RedisConnectionException(
                ConnectionFailureType.UnableToConnect, CommandFlags.None, "WebChat's store is down");
        }
    }
}
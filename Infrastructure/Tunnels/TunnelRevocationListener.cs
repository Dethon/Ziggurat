using System.Net.WebSockets;
using System.Text.Json;
using Domain.DTOs.Tunnel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Infrastructure.Tunnels;

// Closes the tunnel a revoked credential opened, and every tunnel of a household the operator
// suspended, the moment the accounts service says so: connected or paused, or still being admitted
// (TunnelRegistry.BeginAdmission). The relay verifies every open and every resume anyway, so the
// server's next attempt is refused as Revoked or Suspended; this is what takes away the tunnel that is
// already open, without a restart.
//
// Subscribed before the host counts as started, so no tunnel can be admitted while a revocation
// would go unheard: pub/sub reaches only who is listening at that moment.
public sealed class TunnelRevocationListener(
    IConnectionMultiplexer redis,
    TunnelRegistry registry,
    ILogger<TunnelRevocationListener> logger) : IHostedService
{
    private static readonly RedisChannel _revoked = RedisChannel.Literal(TunnelCredentialProtocol.RevokedChannel);
    private static readonly RedisChannel _suspended = RedisChannel.Literal(TunnelCredentialProtocol.SuspendedChannel);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var subscriber = redis.GetSubscriber();
        await subscriber.SubscribeAsync(
            _revoked, Heard<TunnelCredentialRevoked>(revoked => registry.RevokedAsync(revoked.CredentialId)));
        await subscriber.SubscribeAsync(
            _suspended, Heard<HouseholdSuspended>(suspended => registry.SuspendedAsync(suspended.TenantId)));
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var subscriber = redis.GetSubscriber();
        await subscriber.UnsubscribeAsync(_revoked);
        await subscriber.UnsubscribeAsync(_suspended);
    }

    private Action<RedisChannel, RedisValue> Heard<T>(Func<T, Task> act) where T : class =>
        async void (_, message) =>
        {
            try
            {
                if (JsonSerializer.Deserialize<T>((string)message!, JsonSerializerOptions.Web) is { } heard)
                {
                    await act(heard);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "An announcement on {Channel} could not be acted on", typeof(T).Name);
            }
        };
}
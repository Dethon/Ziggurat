using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Server;

namespace Mcp.Hosting;

// Alerts ringing on their people's channels, raised by a server that holds no channel — the timers
// server's timers, Sugary's glucose alarms. A ring goes into the server's inbox for the agent, which
// offers it wherever they are; what is kept here is which are still ringing, by household, so the
// server's own stop finds them and reports them as it reports a satellite's. The agent settles one here
// when it ended elsewhere — dismissed on a channel, or rung out — and one it never says that of is over
// once it has rung its time.
//
// The agent keeps what it rings in memory, and may be away as an alert starts, so one that arrives is handed
// what still rings. It may hold a copy already, which is the same alert (IRingingAlerts).
public sealed class ChannelAlerts : IChannelAlerts
{
    private readonly ConcurrentDictionary<string, ChannelAlertNotification> _ringing = new();
    private readonly ChannelNotificationEmitter _emitter;
    private readonly TimeProvider _time;

    public ChannelAlerts(ChannelNotificationEmitter emitter, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(emitter);
        _emitter = emitter;
        _time = time;
        emitter.AgentArrived += RaiseAgain;
    }

    public async Task<bool> RingAsync(ChannelAlertNotification alert, bool held, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(alert);
        foreach (var (over, _) in _ringing.Where(entry => !StillRings(entry.Value)))
        {
            _ringing.TryRemove(over, out _);
        }

        // Held before it is raised, so a stop that lands while it is being taken still finds it.
        _ringing[alert.AlertId] = alert;
        if (await _emitter.EmitAlertAsync(alert, ct))
        {
            return true;
        }

        if (!held)
        {
            _ringing.TryRemove(alert.AlertId, out _);
        }

        return false;
    }

    public async Task<IReadOnlyList<DismissedAlert>> StopAllAsync(string tenantId, CancellationToken ct)
    {
        var stopped = _ringing.Values
            .Where(alert => alert.TenantId == tenantId && StillRings(alert))
            .Where(alert => _ringing.TryRemove(alert.AlertId, out _))
            .ToList();

        await Task.WhenAll(stopped.Select(alert =>
            _emitter.EmitAlertStoppedAsync(new ChannelAlertStoppedNotification { AlertId = alert.AlertId }, ct)));
        return [.. stopped.Select(alert => new DismissedAlert(alert.Text, alert.Kind))];
    }

    // It ended on a channel, so nothing here holds it as ringing any more.
    public void Settle(string alertId) => _ringing.TryRemove(alertId, out _);

    private bool StillRings(ChannelAlertNotification alert) => alert.EndsAt > _time.GetUtcNow();

    private void RaiseAgain()
    {
        foreach (var alert in _ringing.Values.Where(StillRings))
        {
            _emitter.EmitAlertAsync(alert);
        }
    }
}

public static class ChannelAlertsExtensions
{
    // A channel server that raises alerts for the agent to ring and shows none itself: the alerts it
    // keeps ringing, and the settle_alert the agent tells it with when one ended elsewhere. It rides
    // on the server's inbox, so it comes after AddChannelServer.
    public static IMcpServerBuilder AddChannelAlerts(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.Services.All(descriptor => descriptor.ServiceType != typeof(ChannelNotificationEmitter)))
        {
            throw new InvalidOperationException(
                "AddChannelAlerts rings through this server's channel inbox: call AddChannelServer first.");
        }

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services
            .AddSingleton<ChannelAlerts>()
            .AddSingleton<IChannelAlerts>(sp => sp.GetRequiredService<ChannelAlerts>());
        return builder.WithTools<ChannelAlertSettleTool>();
    }
}
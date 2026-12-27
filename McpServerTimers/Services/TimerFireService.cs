using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Voice;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpServerTimers.Services;

// Polls the timer store once per second and rings each due timer as an insistent alert, on the
// satellites it names or its owner's channels (AlertRinger). No LLM in the fire path. Timers use a
// fixed tighter cadence than alarms and skip the volume ramp (a kitchen countdown must be heard on
// round 1; the ramp is for wake-up alarms).
public sealed class TimerFireService(
    ITimerStore store,
    AlertRinger alerts,
    TimeProvider time,
    ILogger<TimerFireService> logger) : BackgroundService
{
    // Constructed eagerly (not inside ExecuteAsync) so the first tick's due-time is pinned relative to
    // `time` at service-construction, not whenever the base BackgroundService.StartAsync's Task.Run
    // happens to schedule ExecuteAsync onto a pool thread. PeriodicTimer(period, TimeProvider) registers
    // its ITimer with the provider in its own constructor, so a lazily-constructed timer under a
    // FakeTimeProvider can miss an Advance() that races ahead of that scheduling delay.
    private readonly PeriodicTimer _timer = new(TimeSpan.FromSeconds(1), time);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(ct))
            {
                var due = await store.TakeDueAsync(time.GetUtcNow().UtcDateTime, ct);
                foreach (var armed in due)
                {
                    // Not waited for: a ring answers once its words are spoken or given up on, and
                    // the next timer due must not ring late for it.
                    _ = FireAsync(armed, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Host shutting down.
        }
    }

    public override void Dispose()
    {
        _timer.Dispose();
        base.Dispose();
    }

    // One attempt, then the timer is gone — TakeDueAsync already claimed it. Accepted trade, not an
    // oversight: retry and durability aren't worth it for kitchen-scale countdowns on a deliberately
    // non-durable store.
    private async Task FireAsync(ArmedTimer armed, CancellationToken ct)
    {
        try
        {
            // Create refuses a timer with no target and no owner, so one of the two is always there.
            var rang = await alerts.RingAsync(new Alert
            {
                TenantId = armed.TenantId,
                Target = armed.Target,
                People = armed.Owner is { } owner ? [owner] : [],
                Text = armed.Text ?? $"{armed.Id} timer",
                Kind = AnnounceKind.Timer,
                Insistent = Alert.TimerRing,
                AgentId = armed.AgentId
            }, ct);
            logger.Log(rang == AlertRang.Nowhere ? LogLevel.Warning : LogLevel.Information,
                "Timer {TimerId} fired and rang on: {Rang}", armed.Id, rang);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host shutting down.
        }
    }
}
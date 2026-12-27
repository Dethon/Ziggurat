using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Microsoft.Extensions.Logging;

namespace Domain.Alerts;

// Rings an alert where somebody will know of it: on the satellites it names, and on its people's channels when
// no satellite is known to ring — each of them off, the voice server unreachable, the room or satellite gone
// since the alert was set — or when one rings without its words, which says nothing of what it is about
// (user's decisions, 2026-11-06 and 2026-12-27). One heard at a satellite reaches the channels only if nobody
// stops it for long enough. That is the agent's to wait out, which alone hears both that the satellites were
// stopped and where its people are: the raiser learns of no dismissal, and the voice server of no person.
//
// One attempt, and it never throws but for the caller's own cancellation: what it came to is the
// answer, and whether to try again is the caller's.
public sealed class AlertRinger(
    IHouseholdVoices voices, IChannelAlerts channels, TimeProvider time, ILogger<AlertRinger> logger)
{
    public async Task<AlertRang> RingAsync(Alert alert, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(alert);
        var now = time.GetUtcNow();
        var length = RingPlan.Of(alert.Insistent).Length;
        // One id before anything rings, so the satellites and every channel know it by the same one and a
        // dismissal in any place ends it in all.
        var raised = new ChannelAlertNotification
        {
            AlertId = ChannelAlertNotification.NewId(),
            TenantId = alert.TenantId,
            People = alert.People,
            Text = alert.Text,
            Kind = alert.Kind,
            AgentId = alert.AgentId,
            EndsAt = now + length,
            ChannelsFrom = now
        };

        var rung = alert.Target is { } target ? await OnSatellitesAsync(alert, target, raised.AlertId, ct) : null;
        var heard = rung?.Satellites.Any(satellite => satellite.Status == AnnouncementOutcome.Started) is true
            ? AlertRang.Satellites
            : AlertRang.Nowhere;
        if (heard == AlertRang.Nowhere || rung is { Wordless: true })
        {
            return await OnChannelsAsync(raised, heard, ct) ? heard | AlertRang.Channels : heard;
        }

        // A timer, or an alarm written shorter than that, is over by then.
        if (length > Alert.UnansweredAfter)
        {
            await OnChannelsAsync(raised with { ChannelsFrom = now + Alert.UnansweredAfter }, heard, ct);
        }

        return heard;
    }

    // Null when the voice server did not take it, for whatever reason.
    private async Task<AnnounceResponse?> OnSatellitesAsync(
        Alert alert, AnnounceTarget target, string alertId, CancellationToken ct)
    {
        try
        {
            return await voices.For(alert.TenantId).Announcer.StartAsync(new AnnounceRequest
            {
                Target = target,
                Text = alert.Text,
                Kind = alert.Kind,
                Insistent = alert.Insistent,
                AlertId = alertId
            }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The voice server of household {HouseholdId} did not ring an alert; its people's channels do",
                alert.TenantId);
            return null;
        }
    }

    private async Task<bool> OnChannelsAsync(ChannelAlertNotification raised, AlertRang heard, CancellationToken ct)
    {
        var held = heard != AlertRang.Nowhere;
        try
        {
            var taken = await channels.RingAsync(raised, held, ct);
            if (held && !taken)
            {
                logger.LogWarning(
                    "No agent is there to take alert {AlertId} to its people's channels; it is handed over when one is", raised.AlertId);
            }

            return taken;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "An alert could not be raised for its people's channels");
            return false;
        }
    }
}
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Microsoft.Extensions.Logging;

namespace Domain.Alerts;

// Rings an alert until something is known to be heard: on the satellites it names, and on its people's
// channels when no satellite is known to ring — each of them off, the voice server unreachable, the
// room or satellite gone since the alert was set — or when one rings without its words, which says
// nothing of what it is about (user's decisions, 2026-11-06 and 2026-12-27).
//
// One attempt, and it never throws but for the caller's own cancellation: what it came to is the
// answer, and whether to try again is the caller's.
public sealed class AlertRinger(IHouseholdVoices voices, IChannelAlerts channels, ILogger<AlertRinger> logger)
{
    public async Task<AlertRang> RingAsync(Alert alert, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(alert);
        // Each person's alert has its id before anything rings, so the satellites know it by the same
        // one and a dismissal in either place ends it in both.
        var onChannels = alert.People
            .Select(person => new ChannelAlertRequest(
                ChannelAlertRequest.NewId(), person, alert.Text, alert.Kind, alert.AgentId))
            .ToList();

        var rung = alert.Target is { } target
            ? await OnSatellitesAsync(alert, target, [.. onChannels.Select(request => request.AlertId)], ct)
            : null;
        var heard = rung?.Satellites.Any(satellite => satellite.Status == AnnouncementOutcome.Started) is true
            ? AlertRang.Satellites
            : AlertRang.Nowhere;
        if (heard == AlertRang.Satellites && rung is { Wordless: false })
        {
            return heard;
        }

        // Every person's is rung whatever another's came to: one taking it is not the other told.
        var taken = await Task.WhenAll(onChannels.Select(request => OnChannelsAsync(request, ct)));
        return taken.Any(took => took) ? heard | AlertRang.Channels : heard;
    }

    // Null when the voice server did not take it, for whatever reason.
    private async Task<AnnounceResponse?> OnSatellitesAsync(
        Alert alert, AnnounceTarget target, IReadOnlyList<string> alertIds, CancellationToken ct)
    {
        try
        {
            return await voices.For(alert.TenantId).Announcer.StartAsync(new AnnounceRequest
            {
                Target = target,
                Text = alert.Text,
                Kind = alert.Kind,
                Insistent = alert.Insistent,
                AlertIds = alertIds
            }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The voice server of household {HouseholdId} did not ring an alert; its people's channels do",
                alert.TenantId);
            return null;
        }
    }

    private async Task<bool> OnChannelsAsync(ChannelAlertRequest request, CancellationToken ct)
    {
        try
        {
            return await channels.RingAsync(request, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "An alert could not be raised for its person's channels");
            return false;
        }
    }
}
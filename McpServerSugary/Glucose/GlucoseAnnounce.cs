using System.Text.Json;
using Domain.Alerts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Domain.Tools.Sugary.Watches;
using Microsoft.Extensions.Logging;

namespace McpServerSugary.Glucose;

// A glucose watch's alarm: rung as any alert is (AlertRinger), on the satellites its target names and on
// the channels of the person whose sensor it is and of whoever wrote the watch. Its text is said as
// written: a fixed sentence, as a home watch's announcement is, so the detail is a prompt effect's to
// tell.
public sealed class GlucoseAnnounce(AlertRinger alerts, ILogger<GlucoseAnnounce> logger) : IGlucoseAnnounceEffect
{
    private static readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };

    // False when it rang nowhere, which the engine is told so a `once` watch stays armed.
    public async Task<bool> RingAsync(
        FiredGlucoseWatch watch, GlucoseAnnounceEffect effect, GlucoseTriggerFire report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(watch);
        ArgumentNullException.ThrowIfNull(effect);
        var writer = new Account(watch.Subject.TenantId, watch.Watch.WriterUserId);
        var rang = await alerts.RingAsync(new Alert
        {
            TenantId = watch.Subject.TenantId,
            Target = Read<AnnounceTarget>(effect.Target, watch),
            People = writer == watch.Subject ? [watch.Subject] : [watch.Subject, writer],
            Text = effect.Text,
            Kind = AnnounceKind.Alarm,
            // The watch's own when written, each field left out the voice server's alarm default as a home
            // watch's reads. Left out whole, a timer's: with no insistence at all it would be a one-shot
            // the hub keeps nothing of, so nothing could stop it.
            Insistent = Read<InsistentOptions>(effect.Insistent, watch) ?? Alert.TimerRing,
            AgentId = watch.Watch.AgentId
        }, ct);
        logger.Log(rang == AlertRang.Nowhere ? LogLevel.Warning : LogLevel.Information,
            "Glucose watch {WatchId}'s alarm rang on: {Rang}", watch.Watch.Id, rang);
        return rang != AlertRang.Nowhere;
    }

    // One that does not read is left out, and the alarm rings as it would without it rather than not at all.
    private T? Read<T>(System.Text.Json.Nodes.JsonObject? written, FiredGlucoseWatch watch) where T : class
    {
        try
        {
            return written?.Deserialize<T>(_json);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Glucose watch {WatchId}'s {Part} does not read; it rings without it",
                watch.Watch.Id, typeof(T).Name);
            return null;
        }
    }
}
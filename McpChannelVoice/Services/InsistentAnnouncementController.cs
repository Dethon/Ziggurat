using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using Mcp.Hosting;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services;

// Drives an insistent alert: plays the message (High priority) on every targeted online satellite and
// repeats on a gap until acknowledged (out-of-band, via ActiveAlertRegistry) or a safety cap. The
// satellite mics only on local wake, so there is no mic window here — acknowledgment arrives when the
// user wakes a satellite and WyomingSatelliteHost calls ActiveAlertRegistry.Acknowledge.
public sealed class InsistentAnnouncementController(
    SatelliteRegistry registry,
    SatelliteSessionRegistry sessions,
    ITextToSpeech tts,
    VoiceSettings settings,
    ActiveAlertRegistry alerts,
    IMetricsPublisher metrics,
    TimeProvider time,
    IHttpClientFactory httpClientFactory,
    ChannelNotificationEmitter emitter,
    ILogger<InsistentAnnouncementController> logger) : IInsistentAnnouncer
{
    // Longer than any alert's words take to be spoken and said: a satellite still not done with the last round by
    // then takes nothing it is sent, though it is connected.
    private static readonly TimeSpan _lastRoundWithin = TimeSpan.FromMinutes(1);

    public async Task<AnnounceResponse> StartAsync(AnnounceRequest request, CancellationToken ct)
    {
        var targetIds = registry.Resolve(request.Target);
        if (targetIds.Count == 0)
        {
            logger.LogWarning(
                "Insistent announce target not found: id={Id} room={Room} all={All}",
                request.Target.SatelliteId, request.Target.Room, request.Target.All);
            throw new AnnounceTargetNotFoundException("No matching satellites for the requested target.");
        }

        var announcementId = Guid.NewGuid().ToString("N");

        var offlineIds = targetIds.Where(id => sessions.Get(id) is null).ToList();
        offlineIds.ForEach(id => metrics.Publish(new VoiceEvent
        {
            Metric = VoiceMetric.AlarmOffline,
            Outcome = "offline"
        }.About(SatelliteIdentity.Of(id, registry.GetById(id)))));

        if (offlineIds.Count == targetIds.Count)
        {
            // The alarm never rang — exactly when the phone must find out. rounds=0 marks
            // "never spoken"; fire-and-forget so the caller's HTTP response isn't held by the POST.
            _ = Task.Run(() => EscalateAsync(request, targetIds, rounds: 0));
            return new AnnounceResponse
            {
                AnnouncementId = announcementId,
                Satellites = targetIds.Select(id => new AnnouncementOutcome { Id = id, Status = AnnouncementOutcome.Offline }).ToList()
            };
        }

        var plan = RingPlan.Of(request.Insistent);
        var handle = new AlertHandle(new CancellationTokenSource(), targetIds, request.Text, request.Kind, request.AlertId);
        alerts.Register(handle);

        // One synthesis per alert, replayed every round/satellite. Per-satellite voice overrides are not
        // applied to insistent alerts in v1 (single synthesis); the request voice or global voice is used.
        var options = new SynthesisOptions { Voice = request.Voice ?? settings.Tts.OpenAi.Voice };
        var words = new AlertWords(token => tts.SynthesizeAsync(request.Text, options, token), time, logger);
        var first = words.Next(handle.Token);

        var over = Task.Run(() => RunLoopAsync(announcementId, plan, handle, words, first));
        _ = EscalateUnansweredAsync(request, handle, over);

        var satellites = targetIds.Select(id =>
            new AnnouncementOutcome { Id = id, Status = sessions.Get(id) is not null ? AnnouncementOutcome.Started : AnnouncementOutcome.Offline }).ToList();

        // Only a raiser that can ring its people elsewhere waits: it is ringing meanwhile, and any other
        // caller (Home Assistant's bridge) would give up on an answer this slow. One dismissed while its
        // words were awaited has nobody left to tell.
        var wordless = request.AlertId is not null && await first is null && !handle.IsAcknowledged;
        return new AnnounceResponse { AnnouncementId = announcementId, Satellites = satellites, Wordless = wordless };
    }

    private async Task RunLoopAsync(
        string announcementId, RingPlan plan, AlertHandle handle, AlertWords words, Task<IReadOnlyList<AudioChunk>?> first)
    {
        try
        {
            await RingAsync(announcementId, plan, handle, words, first);

            // Out of the registry before what it ended as is read: a wake from here on finds no alert to dismiss.
            alerts.Discard(handle);
            metrics.Publish(AlarmEvent(
                handle.IsAcknowledged ? VoiceMetric.AlarmAcknowledged : VoiceMetric.AlarmUnacknowledged, handle));
            await StopOnChannelsAsync(handle);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Insistent alert {Id} loop failed", announcementId);
        }
        finally
        {
            // Discard BEFORE asking who is still covered, so this alert no longer counts itself.
            alerts.Discard(handle);
            SendSpeakerVolume(handle.SatelliteIds.Where(id => alerts.CountFor(id) == 0), "alert-release");
        }
    }

    // It is over once its last round is, on every satellite that had one (heard, failed, or gone with its
    // satellite, or not taken within _lastRoundWithin), or once somebody stops it.
    private async Task RingAsync(
        string announcementId, RingPlan plan, AlertHandle handle, AlertWords words, Task<IReadOnlyList<AudioChunk>?> first)
    {
        try
        {
            while (true)
            {
                // Re-asserted every round, not once before the loop: a satellite that reconnects
                // mid-alarm comes back with no hold, and one that was rebooting when the loop
                // started never got the first one. Both heal within a round. The satellite's hold
                // is idempotent, so a re-assert to a satellite that already holds costs nothing.
                SendSpeakerVolume(handle.SatelliteIds, "alert-hold");

                var gain = plan.GainFor(handle.Rounds);
                var spoken = handle.Rounds == 0 ? first : words.Next(handle.Token);
                var said = OnlineSessions(handle.SatelliteIds)
                    .Select(session => session.Playback.Enqueue(BuildJob(announcementId, handle, spoken, session, gain)).Completed)
                    .ToList();
                handle.CountRound();

                if (handle.Rounds >= plan.Rounds)
                {
                    await Task.WhenAll(said).WaitAsync(_lastRoundWithin, time, handle.Token);
                    return;
                }

                await Task.Delay(plan.Gap, time, handle.Token);
            }
        }
        catch (OperationCanceledException) when (handle.Token.IsCancellationRequested)
        {
        }
        catch (TimeoutException)
        {
        }
    }

    // A local mute is the user's, but it must not silence a timer or an alarm. The hold unmutes
    // the speaker for the duration of the ring; the release restores whatever the user had set.
    // Both are best-effort: a satellite that never got the hold simply rings at its current level. Written and
    // not waited for: each satellite takes its frames in the order they are written, so the hold still comes
    // before the round, and one that lost its power leaves the write unanswered for minutes.
    private void SendSpeakerVolume(IEnumerable<string> targetIds, string action)
    {
        var evt = WyomingEvent.Header("speaker-volume", new JsonObject { ["action"] = action });
        OnlineSessions(targetIds).ToList()
            .ForEach(session => _ = session.TrySendControlAsync(evt, CancellationToken.None));
    }

    private PlaybackJob BuildJob(
        string announcementId, AlertHandle handle, Task<IReadOnlyList<AudioChunk>?> words, SatelliteSession session, double gain) =>
        new(
            Label: $"alarm:{announcementId}",
            // The only place the alarm kind is minted. This controller handles exactly the insistent
            // announces — timers and alarms — so the satellite's non-attenuated alert route is
            // reached by those and nothing else.
            Kind: PlaybackKind.Alarm,
            Priority: AnnouncePriority.High,
            Audio: RoundAsync(handle.Kind, words, gain),
            // At first audio, so a round counts as played only once the alert actually reached the
            // speaker rather than when the queue reached the job.
            OnFirstAudio: _ =>
            {
                metrics.Publish(new VoiceEvent
                {
                    Metric = VoiceMetric.AnnouncePlayed,
                    Priority = AnnouncePriority.High.ToString()
                }.About(session));
                return Task.CompletedTask;
            },
            // Dismissed, it takes its own rounds back, said or still queued, and nothing else a satellite says.
            CalledOff: handle.Token);

    private IEnumerable<SatelliteSession> OnlineSessions(IEnumerable<string> targetIds) =>
        targetIds.Select(sessions.Get).Where(s => s is not null).Select(s => s!);

    // Reported about the first target: an alert covering several satellites is one ring, and the
    // metric names where it was aimed. Stamped through the same identity as every other report, so
    // the room and the household cannot go missing from it.
    private VoiceEvent AlarmEvent(VoiceMetric metric, AlertHandle handle) =>
        new VoiceEvent { Metric = metric, DurationMs = handle.Rounds }
            .About(SatelliteIdentity.Of(handle.SatelliteIds[0], registry.GetById(handle.SatelliteIds[0])));

    // The tone at once, then the words when they are there. The next round cuts this one off, so one
    // still waiting for its words holds nothing up.
    private static async IAsyncEnumerable<AudioChunk> RoundAsync(
        AnnounceKind kind, Task<IReadOnlyList<AudioChunk>?> words, double gain,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return Louder(AlarmTone.Chunk(kind), gain);
        foreach (var chunk in await words.WaitAsync(ct) ?? [])
        {
            yield return Louder(chunk, gain);
        }
    }

    private static AudioChunk Louder(AudioChunk chunk, double gain) =>
        chunk with { Data = PcmGain.Apply(chunk.Data, gain) };

    // Stopped at a satellite, or by ./dismiss: wherever else it rings, it stops there too. The agent
    // holds which alerts are ringing, and one that is not is nothing to it.
    private async Task StopOnChannelsAsync(AlertHandle handle)
    {
        if (handle is { IsAcknowledged: true, OnAChannel: false, AlertId: { } alertId })
        {
            await emitter.EmitAlertStoppedAsync(new ChannelAlertStoppedNotification { AlertId = alertId });
        }
    }

    // An alarm nobody stops is told of elsewhere, once: when it has gone unanswered long enough, or as soon as it
    // has rung out, where that is sooner.
    private async Task EscalateUnansweredAsync(AnnounceRequest request, AlertHandle handle, Task over)
    {
        try
        {
            await over.WaitAsync(Alert.UnansweredAfter, time);
        }
        catch (TimeoutException)
        {
        }

        if (!handle.IsAcknowledged)
        {
            await EscalateAsync(request, handle.SatelliteIds, handle.Rounds);
        }
    }

    // An ALARM (never a timer) is handed to HA via webhook so an automation can notify another channel.
    // Fire-and-forget: failures are logged, never retried.
    private async Task EscalateAsync(AnnounceRequest request, IReadOnlyList<string> targetIds, int rounds)
    {
        var url = settings.Announce.Escalation.WebhookUrl;
        if (request.Kind != AnnounceKind.Alarm || string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            var client = httpClientFactory.CreateClient(nameof(InsistentAnnouncementController));
            using var response = await client.PostAsJsonAsync(
                url, new { text = request.Text, satellites = targetIds, rounds });
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Alarm escalation webhook returned {Status}", response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Alarm escalation webhook failed");
        }
    }
}
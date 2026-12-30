using System.Text.Json.Nodes;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using Infrastructure.Clients.Speech;
using Infrastructure.Voice.Endpointing;
using McpChannelVoice.Services;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// One run of the link to a satellite, driven by pushing Wyoming events into it and reading back what
// the satellite would have received. The host assembles the connection, so everything under the
// wire is the real thing — the satellite session, both registries, the arbiter, the coordinator, the
// capture session, the silence gate and its factory, the transcript dispatcher and the metric
// publishes. Only the socket is gone.
//   SatelliteConnectionTests.cs              wake, the capture it opens, and the dispatch
//   SatelliteConnectionTests.Harness.cs      the connection under test and its fake verifiers
//   SatelliteConnectionTests.Unwind.cs       a link that drops or faults
//   SatelliteConnectionTests.FollowUp.cs     the wake-free follow-up window
//   SatelliteConnectionTests.Speaker.cs      speaker verification, final and early
//   SatelliteConnectionTests.Speculation.cs  decoding from a pause before the capture ends
public partial class SatelliteConnectionTests
{
    // Stands in for the agent answering, by the route SendReplyTool takes: a segment played, the stream ended.
    private static void SpeakOneReplySegment(SatelliteSession session)
    {
        session.Turn.BeginSegment().Complete();
        session.Turn.EndStream();
    }

    // Constant-amplitude S16LE. 3200 bytes = 100 ms at 16 kHz mono.
    private static byte[] Pcm(short value, int bytes = 3200)
    {
        var buf = new byte[bytes];
        for (var i = 0; i + 1 < buf.Length; i += 2)
        {
            buf[i] = (byte)(value & 0xFF);
            buf[i + 1] = (byte)((value >> 8) & 0xFF);
        }
        return buf;
    }

    private static async Task UntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met");
            }
            await Task.Delay(20);
        }
    }

    private static async Task StopAsync(Task run, CancellationTokenSource cts)
    {
        await cts.CancelAsync();
        try
        { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch { /* the run throws or cancels as the link ends */ }
    }

    [Fact]
    public async Task Wake_CommandRunsOnFromTheWakeWord_UsesTheRoomLevelTheSatelliteMeasured()
    {
        // Field report 2026-07-30 ("it starts processing while I'm still talking"): with no gap after
        // the wake word the noise floor froze at the speaker's own level. The idle room level the
        // satellite reports caps it.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = new Harness
        {
            Wyoming = new WyomingClientSettings
            {
                ReconnectDelaySeconds = 1,
                SilenceRmsThreshold = 500,
                TrailingSilenceMs = 200,
                MaxUtteranceMs = 10_000,
                MinSpeechMs = 100
            },
            Voice = new VoiceSettings { AgentId = "nabu", FollowUp = new FollowUpSettings { Enabled = false } },
            Config = new SatelliteConfig { Identity = "household", Room = "Office", WakeWord = "ok_nabu" },
            TranscriptText = "baja el volumen al diez por ciento"
        };
        var connection = h.Build("office-01");
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake(new JsonObject
        {
            ["source"] = "wake",
            ["wake_rms"] = 9000.0,
            // Measured on the satellite while idle: no wake word, no capture, just the room.
            ["room_rms"] = 60.0
        });
        h.SendAudio(8000, 4);  // the command starts on the very first frame — no pre-roll gap
        h.SendAudio(2000, 8);  // a quieter clause: 12 dB under the peak, still far above the clamp
        h.SendAudio(0, 20);    // the user actually stops

        var msg = await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token);
        msg.Content.ShouldBe("baja el volumen al diez por ciento");
        // The whole command reached STT: 12 spoken chunks plus the trailing run that ended it. An
        // uncapped floor endpoints inside the quieter clause (or drops the turn as no-speech).
        h.ChunksTranscribed.ShouldBeGreaterThanOrEqualTo(12);

        await StopAsync(run, cts);
    }

    // Only run-pipeline carries the wake metadata; audio-start announces the same turn without it.
    // RmsOffsetDb is calibrated from WakeTriggered, so a wrong value is worse than a missing one:
    // a signal arriving after the turn opened is not attributed to it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Wake_MetadataOnRunPipelineWithAudioStart_AttributesSignalToTheTurnThatOpened(
        bool runPipelineFirst)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = new Harness();
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        var format = new JsonObject { ["rate"] = 16_000, ["width"] = 2, ["channels"] = 1 };
        var runPipeline = WyomingEvent.Header("run-pipeline", new JsonObject
        {
            ["source"] = "wake",
            ["wake_rms"] = 1234.5,
            ["wake_score"] = 0.87
        });
        // The other announcement of the same turn: a mic-stream open, carrying no wake metadata.
        var audioStart = WyomingEvent.Header("audio-start", format.DeepClone().AsObject());

        h.Send(runPipelineFirst ? runPipeline : audioStart);
        h.Send(runPipelineFirst ? audioStart : runPipeline);

        // Pre-roll gap: real captures open on ambient frames (wake-detection latency), seeding the
        // AdaptiveLevelTracker's noise floor before speech. The captures in these tests open so unless a test says otherwise.
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);

        await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token);
        await UntilAsync(() => h.WrittenOfType("transcript").Count > 0, TimeSpan.FromSeconds(10));

        var wakes = h.PublishedOf(VoiceMetric.WakeTriggered);
        wakes.Length.ShouldBe(1);
        // Reversed, audio-start opened the turn first: unknown is the only honest answer.
        wakes[0].WakeRms.ShouldBe(runPipelineFirst ? 1234.5 : null);
        wakes[0].WakeScore.ShouldBe(runPipelineFirst ? 0.87 : null);

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Wake_ThenSilence_ReArmsWithoutWaitingForMaxUtterance()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = new Harness
        {
            Voice = new VoiceSettings
            {
                AgentId = "mycroft",
                FollowUp = new FollowUpSettings
                { Enabled = true, Chime = false, PlaybackTailMs = 0, WindowMs = 800 }
            }
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        // 1.2 s of silence: past the 800 ms no-speech window, well under the 3000 ms max utterance.
        h.SendAudio(0, 12);

        await UntilAsync(() => h.WrittenOfType("transcript").Count > 0, TimeSpan.FromSeconds(8));
        h.WrittenOfType("transcript")[0].Data["text"]!.GetValue<string>().ShouldBe("");
        h.Emitter.Received().Count.ShouldBe(0);

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Wake_WithoutUtterance_AcknowledgesActiveAlertOnThatSatellite()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // STT returns empty, so the ack can only come from the wake.
        var h = new Harness { TranscriptText = "" };
        using var alertCts = new CancellationTokenSource();
        h.Alerts.Register(new AlertHandle(alertCts, ["kitchen-01"], "test alert", AnnounceKind.Alarm));
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();

        await UntilAsync(() => alertCts.IsCancellationRequested, TimeSpan.FromSeconds(5));
        alertCts.IsCancellationRequested.ShouldBeTrue();

        await StopAsync(run, cts);
    }

    // One a wake, and none for a follow-up, whose reply comes seconds after the last one was said.
    [Fact]
    public async Task Wake_WarmsTheSpeechServerInTheSatellitesVoice_AndAFollowUpDoesNot()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = new Harness
        {
            Voice = new VoiceSettings
            {
                AgentId = "mycroft",
                FollowUp = new FollowUpSettings { Enabled = true, Chime = false, PlaybackTailMs = 0, WindowMs = 2000 },
                Tts = new TtsSettings { WarmUpAtWake = true, OpenAi = new OpenAiTtsConfig { Voice = "em_santa" } }
            }
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        await UntilAsync(() => h.Speech.Finished == 1, TimeSpan.FromSeconds(10));
        h.Speech.Asked.ShouldHaveSingleItem().Voice.ShouldBe("em_santa");

        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);
        await h.Emitter.ReceivedAtLeastAsync(1, TimeSpan.FromSeconds(10), cts.Token);
        SpeakOneReplySegment(connection.Session);
        await UntilAsync(() => connection.Mic.IsOpen, TimeSpan.FromSeconds(10));
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);
        await h.Emitter.ReceivedAtLeastAsync(2, TimeSpan.FromSeconds(10), cts.Token);
        h.Speech.Asked.Count.ShouldBe(1);

        await StopAsync(run, cts);
    }

    // A follow-up and a wake during a conversation go on in it, and its prompt was read as it opened.
    [Fact]
    public async Task Wake_PrimesThePromptOfAConversationItOpens_AndOfNoneUnderWay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = new Harness
        {
            Voice = new VoiceSettings
            {
                AgentId = "mycroft", PrimePromptAtWake = true, FollowUp = new FollowUpSettings { Enabled = false }
            }
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        await UntilAsync(() => h.Prompts.Asked.Count == 1, TimeSpan.FromSeconds(10));
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);
        await h.Emitter.ReceivedAtLeastAsync(1, TimeSpan.FromSeconds(10), cts.Token);
        SpeakOneReplySegment(connection.Session);
        await UntilAsync(() => !connection.Mic.IsOpen, TimeSpan.FromSeconds(10));

        await UntilAsync(
            () =>
            {
                h.SendWake();
                return connection.Mic.IsOpen;
            },
            TimeSpan.FromSeconds(10));
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);
        await h.Emitter.ReceivedAtLeastAsync(2, TimeSpan.FromSeconds(10), cts.Token);

        h.Prompts.Asked.Count.ShouldBe(1);

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Dispatch_Stamp_IsTakenBeforeTheDispatchSoItsOwnWorkIsMeasured()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var h = new Harness { CreateConversationDelay = TimeSpan.FromSeconds(1) };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);

        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(20), cts.Token)).Content.ShouldBe("hola");
        await UntilAsync(() => h.WrittenOfType("transcript").Count > 0, TimeSpan.FromSeconds(10));

        long? stamp = null;
        await UntilAsync(() => (stamp ??= connection.Session.Turn.TryConsumeDispatchedAt()) is not null,
            TimeSpan.FromSeconds(5));
        stamp.ShouldNotBeNull();

        // DispatchAsync does real work (create_conversation, the channel write, a Redis publish):
        // stamped right after STT, it lands inside AgentRoundTripMs.
        var afterStt = TimeProvider.System.GetElapsedTime(h.SttFinishedAt, stamp!.Value);
        afterStt.ShouldBeGreaterThanOrEqualTo(TimeSpan.Zero);
        afterStt.ShouldBeLessThan(TimeSpan.FromMilliseconds(500));

        await StopAsync(run, cts);
    }
}
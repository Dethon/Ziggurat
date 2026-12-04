using Domain.DTOs.Channel;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using McpChannelVoice.Settings;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// Speaker verification: the final verdict on the whole capture, and the early mark while it is open.
public partial class SatelliteConnectionTests
{
    [Fact]
    public async Task Speaker_Conclusive_EmitsIdentifiedPersonAsSender()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = new Harness
        {
            // EarlyVerifyMs = 0 keeps the fake off the early-close path.
            Voice = new VoiceSettings
            {
                AgentId = "mycroft",
                FollowUp = new FollowUpSettings { Enabled = false },
                SpeakerVerification = new SpeakerVerificationSettings { EarlyVerifyMs = 0 }
            },
            Verifier = new IdentifyingVerifier("fran"),
            Accounts = new FakeAccountResolver().Holding("fran", "t-home", "Fran")
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);

        var msg = await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token);
        msg.Content.ShouldBe("hola");
        msg.Sender.ShouldBe("Fran"); // the matched profile's account, under its name, not "household"
        msg.Principal!.Account.ShouldBe(new Account("t-home", "fran"));

        // The TSE policy is keyed off TargetSpeaker, so the verdict must reach the STT chain too.
        h.SttOptions.ShouldNotBeNull();
        h.SttOptions!.TargetSpeaker.ShouldBe("fran");

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Speaker_Unknown_RejectsCaptureWithoutSttAndPublishesMetric()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = new Harness { Verifier = new RejectingVerifier() };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        // 1000 ms of speech clears the default 800 ms MinVerifySpeechMs; less would be Skipped.
        h.SendAudio(8000, 10);
        h.SendAudio(0, 6);

        await UntilAsync(() => h.WrittenOfType("transcript").Count > 0, TimeSpan.FromSeconds(10));
        // The closing transcript re-arms the satellite without STT.
        h.WrittenOfType("transcript")[0].Data["text"]!.GetValue<string>().ShouldBe("");

        h.Stt.Verify(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(),
                                            It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()),
            Times.Never());

        var rejection = h.PublishedOf(VoiceMetric.UtteranceRejected).SingleOrDefault();
        rejection.ShouldNotBeNull();
        rejection!.Outcome.ShouldBe("unknown_speaker");
        rejection.Similarity.ShouldBe(0.12);

        // The capture ends before EarlyVerifyMs (5 s), so only the final, additive pass runs: that is
        // SpeakerVerifyMs. The early pass has its own member, asserted below.
        var verify = h.PublishedOf(VoiceMetric.SpeakerVerifyMs);
        verify.Length.ShouldBe(1);
        verify.ShouldAllBe(e => e.DurationMs != null && e.DurationMs >= 0);
        verify.ShouldAllBe(e => e.Outcome == "final");
        h.PublishedOf(VoiceMetric.SpeakerVerifyEarlyMs).ShouldBeEmpty();

        // The gate ends on the second of 6 silent frames (TrailingSilenceMs 200), not on the 600 ms
        // that kept arriving. Published for rejected captures too: tuning needs them.
        var tail = h.PublishedOf(VoiceMetric.EndpointTailMs).SingleOrDefault();
        tail.ShouldNotBeNull();
        tail!.DurationMs.ShouldBe(200);
        tail.EndReason.ShouldBe("trailing_silence");

        h.Emitter.Received().ShouldBeEmpty(); // no message notification reached the agent

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task EarlyMark_NoSpeechYet_KeepsMicOpenForLateSpeech()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        // Small enough to keep the test fast; the delay below straddles it with room for jitter.
        const int earlyVerifyMs = 150;
        var h = new Harness
        {
            Voice = new VoiceSettings
            {
                AgentId = "mycroft",
                FollowUp = new FollowUpSettings
                { Enabled = true, Chime = false, PlaybackTailMs = 0, WindowMs = 800 },
                SpeakerVerification = new SpeakerVerificationSettings { EarlyVerifyMs = earlyVerifyMs }
            },
            Verifier = new GatedToneVerifier(minSpeechMs: 300, knownSample: 8000)
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);

        await h.Emitter.ReceivedAtLeastAsync(1, TimeSpan.FromSeconds(10), cts.Token);
        SpeakOneReplySegment(connection.Session);
        await UntilAsync(() => connection.Mic.IsOpen, TimeSpan.FromSeconds(10));

        // Wall-clock delay, not more audio, so the early mark elapses with speech still exactly zero:
        // the production symptom.
        h.SendAudio(0, 1);
        await Task.Delay(TimeSpan.FromMilliseconds(earlyVerifyMs + 450), cts.Token);

        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);

        await h.Emitter.ReceivedAtLeastAsync(2, TimeSpan.FromSeconds(15), cts.Token);
        h.Emitter.Received().Count.ShouldBe(2);

        h.PublishedOf(VoiceMetric.UtteranceRejected)
            .Any(e => e.Outcome == "unknown_speaker_early").ShouldBeFalse();

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task EarlyMark_ContinuousUnknownVoice_StillEarlyRejects()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        const int earlyVerifyMs = 150;
        var h = new Harness
        {
            Voice = new VoiceSettings
            {
                AgentId = "mycroft",
                FollowUp = new FollowUpSettings { Enabled = false },
                SpeakerVerification = new SpeakerVerificationSettings { EarlyVerifyMs = earlyVerifyMs }
            },
            Verifier = new GatedToneVerifier(minSpeechMs: 300, knownSample: 8000)
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        // A talking TV: an unknown tone that latches as speech, with no trailing silence, so only
        // wall-clock time passes while the capture stays open.
        h.SendAudio(0, 1);
        h.SendAudio(3000, 4);

        await UntilAsync(() => h.WrittenOfType("transcript").Count > 0, TimeSpan.FromSeconds(10));
        h.WrittenOfType("transcript")[0].Data["text"]!.GetValue<string>().ShouldBe("");

        h.Stt.Verify(s => s.TranscribeAsync(It.IsAny<IAsyncEnumerable<AudioChunk>>(),
                                            It.IsAny<TranscriptionOptions>(), It.IsAny<CancellationToken>()),
            Times.Never());

        var rejection = h.PublishedOf(VoiceMetric.UtteranceRejected).SingleOrDefault();
        rejection.ShouldNotBeNull();
        rejection!.Outcome.ShouldBe("unknown_speaker_early");
        (rejection.SpeechMs ?? 0).ShouldBeGreaterThanOrEqualTo(300L);

        // The only coverage of the early pass: it overlaps the utterance, so it is SpeakerVerifyEarlyMs,
        // never averaged with the additive SpeakerVerifyMs.
        var verify = h.PublishedOf(VoiceMetric.SpeakerVerifyEarlyMs).SingleOrDefault();
        verify.ShouldNotBeNull();
        verify!.Outcome.ShouldBe("early");
        (verify.DurationMs ?? -1).ShouldBeGreaterThanOrEqualTo(0L);
        verify.Similarity.ShouldBe(0.213); // GatedToneVerifier's fixed Rejected similarity
        h.PublishedOf(VoiceMetric.SpeakerVerifyMs).ShouldBeEmpty();

        h.Emitter.Received().ShouldBeEmpty(); // no message notification reached the agent

        await StopAsync(run, cts);
    }
}
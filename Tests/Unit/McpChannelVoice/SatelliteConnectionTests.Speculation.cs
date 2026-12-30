using Domain.DTOs.Metrics.Enums;
using McpChannelVoice.Services.Tse;
using McpChannelVoice.Services.Verification;
using McpChannelVoice.Settings;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

public partial class SatelliteConnectionTests
{
    // A pause past Stt.SpeculateAfterMs starts the decode while the gate waits out its trailing
    // silence; a capture that ends on that same pause is dispatched from it.
    private static Harness SpeculatingHarness(TseSettings? tse = null) => new()
    {
        Wyoming = new WyomingClientSettings
        {
            ReconnectDelaySeconds = 1,
            SilenceRmsThreshold = 500,
            TrailingSilenceMs = 600,
            MaxUtteranceMs = 5000,
            MinSpeechMs = 100
        },
        Voice = new VoiceSettings
        {
            AgentId = "mycroft",
            FollowUp = new FollowUpSettings { Enabled = false },
            Stt = new SttSettings { SpeculateAfterMs = 200 },
            Tse = tse ?? new TseSettings()
        },
        TranscriptFor = chunks => $"chunks:{chunks}"
    };

    [Fact]
    public async Task Speculation_CaptureEndsOnThePause_DispatchesTheDecodeStartedAtThePause()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 8);

        // The capture as it stood 200 ms into the pause: 1 + 4 + 2 chunks, not the whole 1 + 4 + 6.
        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Content.ShouldBe("chunks:7");
        h.DecodedChunkCounts().ShouldBe([7]);
        h.PublishedOf(VoiceMetric.SpeculativeSttMs).ShouldHaveSingleItem().Outcome.ShouldBe("used");
        h.PublishedOf(VoiceMetric.SttLatencyMs).ShouldHaveSingleItem();

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Speculation_SpeechResumesAfterThePause_DiscardsTheEarlierDecode()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 3);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 8);

        // The second pause's capture: 1 + 4 + 3 + 4 + 2 chunks.
        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Content.ShouldBe("chunks:14");
        await UntilAsync(() => h.PublishedOf(VoiceMetric.SpeculativeSttMs).Length == 2, TimeSpan.FromSeconds(5));
        h.PublishedOf(VoiceMetric.SpeculativeSttMs).Select(e => e.Outcome)
            .ShouldBe(["discarded", "used"], ignoreOrder: true);

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Speculation_TseWouldSkip_ReusesTheDecodeAndReportsTheSkipOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness(new TseSettings { Mode = TseMode.Always });
        h.TseClient = new Mock<ITseExtractorClient>().Object;
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 8);

        // No verifier, no target speaker: TSE skips, so the raw decode is what the chain would decode.
        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Content.ShouldBe("chunks:7");
        h.PublishedOf(VoiceMetric.TseSkipped).ShouldHaveSingleItem().Outcome.ShouldBe("no_speaker");

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Speculation_TseWouldExtract_DecodesTheWholeCaptureThroughTse()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness(new TseSettings { Mode = TseMode.Always });
        var tse = new Mock<ITseExtractorClient>();
        tse.Setup(t => t.ExtractAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TseExtractReply(null, false));
        h.TseClient = tse.Object;
        h.Verifier = new IdentifyingVerifier("fran");
        h.Accounts = new FakeAccountResolver().Holding("fran", "t-home", "Fran");
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 8);

        // A recognised speaker gives TSE a target; the raw speculative decode cannot stand in for it.
        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Content.ShouldBe("chunks:11");
        tse.Verify(t => t.ExtractAsync(It.IsAny<byte[]>(), "fran", It.IsAny<CancellationToken>()), Times.Once());

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Speculation_Off_DecodesTheWholeCaptureOnce()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        h.Voice = h.Voice with { Stt = new SttSettings { SpeculateAfterMs = 0 } };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 8);

        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Content.ShouldBe("chunks:11");
        h.DecodedChunkCounts().ShouldBe([11]);
        h.PublishedOf(VoiceMetric.SpeculativeSttMs).ShouldBeEmpty();

        await StopAsync(run, cts);
    }

    // Speculation decodes before the speaker check, so a stranger's audio reaches whisper; the
    // verdict on the whole capture still decides, and a rejection discards the decode.
    [Fact]
    public async Task Speculation_RejectedSpeaker_DispatchesNothingAndDiscardsTheDecode()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        h.Verifier = new RejectingVerifier();
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 10);
        h.SendAudio(0, 8);

        await UntilAsync(() => h.WrittenOfType("transcript").Count > 0, TimeSpan.FromSeconds(10));
        h.PublishedOf(VoiceMetric.UtteranceRejected).ShouldHaveSingleItem().Outcome.ShouldBe("unknown_speaker");
        await UntilAsync(() => h.PublishedOf(VoiceMetric.SpeculativeSttMs).Length == 1, TimeSpan.FromSeconds(5));
        h.PublishedOf(VoiceMetric.SpeculativeSttMs).Single().Outcome.ShouldBe("discarded");
        h.Emitter.Received().ShouldBeEmpty();

        await StopAsync(run, cts);
    }

    // A capture closed without a turn never reaches the claim, so its decode is discarded at close.
    [Fact]
    public async Task Speculation_CaptureClosedWithoutATurn_DiscardsTheDecodeAsItCloses()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        h.Voice = h.Voice with
        {
            SpeakerVerification = new SpeakerVerificationSettings { EarlyVerifyMs = 300 }
        };
        h.Verifier = new GatedToneVerifier(minSpeechMs: 800, knownSample: 1234);
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        // A pause long enough to decode from, too short to end the capture: the early mark rejects it.
        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 10);
        h.SendAudio(0, 3);

        await UntilAsync(() => h.WrittenOfType("transcript").Count > 0, TimeSpan.FromSeconds(10));
        await UntilAsync(() => h.PublishedOf(VoiceMetric.SpeculativeSttMs).Length == 1, TimeSpan.FromSeconds(5));
        h.PublishedOf(VoiceMetric.SpeculativeSttMs).Single().Outcome.ShouldBe("discarded");

        await StopAsync(run, cts);
    }

    // The check runs beside the decode, inside the trailing silence, rather than after it. It hears the
    // capture as the gate will end it — 1 + 10 + 2 chunks and the four of silence still to come — since a
    // shorter tail scores every voice higher against bars tuned on whole captures.
    [Fact]
    public async Task Speculation_SpeakerCheck_RunsAtThePauseOnTheAudioTheTurnWillEndWith()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        var verifier = new ScriptedVerifier(minSpeechMs: 800, Fran);
        h.Verifier = verifier;
        h.Accounts = new FakeAccountResolver().Holding("fran", "t-home", "Fran");
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 10);
        h.SendAudio(0, 3);
        await UntilAsync(() => verifier.Checked().Length == 1, TimeSpan.FromSeconds(10));
        connection.Mic.IsOpen.ShouldBeTrue();

        h.SendAudio(0, 5);
        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Sender.ShouldBe("Fran");
        verifier.Checked().ShouldBe([17]);
        h.PublishedOf(VoiceMetric.SpeakerVerifyMs).ShouldHaveSingleItem().Similarity.ShouldBe(0.91);

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Speculation_SpeechResumesAfterThePause_TheEarlierSpeakerCheckDecidesNothing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        var verifier = new ScriptedVerifier(minSpeechMs: 800, Stranger, Fran);
        h.Verifier = verifier;
        h.Accounts = new FakeAccountResolver().Holding("fran", "t-home", "Fran");
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 10);
        h.SendAudio(0, 3);
        await UntilAsync(() => verifier.Checked().Length == 1, TimeSpan.FromSeconds(10));
        h.SendAudio(8000, 4);
        h.SendAudio(0, 8);

        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Sender.ShouldBe("Fran");
        verifier.Checked().ShouldBe([17, 24]);
        h.PublishedOf(VoiceMetric.UtteranceRejected).ShouldBeEmpty();

        await StopAsync(run, cts);
    }

    // A wake turn too short to judge is let through, whatever the pause's check made of it: the check
    // starts before anybody asks whether the turn is a wake's or a follow-up's.
    [Fact]
    public async Task Speculation_WakeTurnTooShortToJudge_IsNotRejectedByThePausesCheck()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        h.Verifier = new ScriptedVerifier(minSpeechMs: 800, Stranger);
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 8);

        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Content.ShouldBe("chunks:7");

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Speculation_ShortFollowUpByAStranger_IsRejectedByThePausesCheck()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        h.Voice = h.Voice with
        {
            FollowUp = new FollowUpSettings { Enabled = true, Chime = false, PlaybackTailMs = 0, WindowMs = 2000 },
            SpeakerVerification = new SpeakerVerificationSettings { EarlyVerifyMs = 0 }
        };
        var verifier = new ScriptedVerifier(minSpeechMs: 800, Fran, Stranger);
        h.Verifier = verifier;
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 10);
        h.SendAudio(0, 8);
        await h.Emitter.ReceivedAtLeastAsync(1, TimeSpan.FromSeconds(10), cts.Token);
        SpeakOneReplySegment(connection.Session);
        await UntilAsync(() => connection.Mic.IsOpen, TimeSpan.FromSeconds(10));

        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 8);

        await UntilAsync(() => h.PublishedOf(VoiceMetric.UtteranceRejected).Length == 1, TimeSpan.FromSeconds(10));
        verifier.Checked().ShouldBe([17, 11]);
        h.Emitter.Received().Count.ShouldBe(1);

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task Speculation_SpeakerCheckFailsAtThePause_TheWholeCaptureIsChecked()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = SpeculatingHarness();
        var verifier = new ScriptedVerifier(
            minSpeechMs: 800,
            () => Task.FromException<SpeakerVerification>(new InvalidOperationException("no model")),
            Fran);
        h.Verifier = verifier;
        h.Accounts = new FakeAccountResolver().Holding("fran", "t-home", "Fran");
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        h.SendWake();
        h.SendAudio(0, 1);
        h.SendAudio(8000, 10);
        h.SendAudio(0, 8);

        (await h.Emitter.FirstAsync(TimeSpan.FromSeconds(10), cts.Token)).Sender.ShouldBe("Fran");
        verifier.Checked().Length.ShouldBe(2);

        await StopAsync(run, cts);
    }
}
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// The microphone knows nothing about turns. What it does own is the pairing a listening path used
// to have to remember: closing a capture and telling the room-noise memory what it measured are one
// act, so a path that closes cannot forget to pay.
public class MicrophoneTests
{
    private static readonly SatelliteConfig _config = new() { Identity = "household", Room = "Kitchen" };
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(10);

    private static SilenceGateFactory Gates() => new(
        // The threshold sits above every level fed below, so nothing latches as speech and the
        // capture spends its whole window measuring the background.
        new VoiceSettings { FollowUp = new FollowUpSettings { WindowMs = 2000 } },
        new WyomingClientSettings { SilenceRmsThreshold = 20_000 },
        new FakeTimeProvider(DateTimeOffset.UtcNow));

    private static void Feed(Microphone mic, short amplitude, int times)
    {
        var pcm = new byte[3200];
        for (var i = 0; i < pcm.Length; i += 2)
        {
            pcm[i] = (byte)(amplitude & 0xFF);
            pcm[i + 1] = (byte)(amplitude >> 8);
        }
        var chunk = new AudioChunk { Data = pcm, Format = AudioFormat.WyomingStandard };
        Enumerable.Range(0, times).ToList().ForEach(_ => mic.Feed(chunk));
    }

    private static Microphone NewMic(SilenceGateFactory gates, TimeProvider? time = null) =>
        new("kitchen-01", gates, time ?? new FakeTimeProvider());

    private static UtteranceCapture Open(Microphone mic, SilenceGateFactory gates) =>
        mic.Open(gates.Create("kitchen-01", _config), new ChunkHistory(TimeProvider.System, TimeSpan.FromSeconds(5)));

    [Fact]
    public void IsOpen_AcrossOpenAndClose_ReportsWhetherTheMicrophoneIsListening()
    {
        var gates = Gates();
        var mic = NewMic(gates);
        mic.IsOpen.ShouldBeFalse();

        var capture = Open(mic, gates);
        mic.IsOpen.ShouldBeTrue();

        mic.Close(capture);
        mic.IsOpen.ShouldBeFalse();
    }

    [Fact]
    public void Close_ACaptureThatIsNoLongerTheOpenOne_LeavesTheLiveOneAttached()
    {
        // Closing is by identity: a late close from a capture that has already been replaced (an
        // arbitration abort racing the next turn's open) must detach nothing, or the live capture
        // stops receiving audio while the satellite is still streaming it.
        var gates = Gates();
        var mic = NewMic(gates);

        var replaced = Open(mic, gates);
        Open(mic, gates);

        mic.Close(replaced);

        mic.IsOpen.ShouldBeTrue();
    }

    [Fact]
    public async Task Feed_NoCaptureOpen_ReachesNothingAndDoesNotThrow()
    {
        var gates = new SilenceGateFactory(
            new VoiceSettings { FollowUp = new FollowUpSettings { WindowMs = 2000 } },
            new WyomingClientSettings
            {
                SilenceRmsThreshold = 500,
                TrailingSilenceMs = 200,
                MaxUtteranceMs = 1000,
                MinSpeechMs = 100
            },
            new FakeTimeProvider(DateTimeOffset.UtcNow));
        var mic = NewMic(gates);

        // Nothing open: feeding is a safe no-op.
        Should.NotThrow(() => Feed(mic, 8000, times: 1));

        var capture = Open(mic, gates);
        Feed(mic, 0, times: 1);        // pre-roll gap seeds the floor
        Feed(mic, 8000, times: 2);
        Feed(mic, 0, times: 2);
        (await capture.Completed).ShouldBe(CaptureOutcome.Ended);

        mic.Close(capture);
        Should.NotThrow(() => Feed(mic, 8000, times: 1));
    }

    [Fact]
    public async Task Close_ANoSpeechCapture_PaysWhatItMeasuredIntoTheRoomNoiseMemory()
    {
        // The memory is only observable through the next gate built on the same satellite: it caps
        // that gate's floor. A capture that closed without paying leaves the next one uncapped.
        var gates = Gates();
        var mic = NewMic(gates);

        var first = Open(mic, gates);
        Feed(mic, 300, times: 25);   // a whole no-speech window of quiet background
        (await first.Completed).ShouldBe(CaptureOutcome.NoSpeech);
        mic.Close(first);

        var second = Open(mic, gates);
        Feed(mic, 900, times: 10);

        second.Stats.FloorRms.ShouldBe(300, tolerance: 20);
    }

    [Fact]
    public async Task TryAbort_ACaptureIsOpen_AbandonsIt()
    {
        var gates = Gates();
        var mic = NewMic(gates);
        var capture = Open(mic, gates);

        mic.TryAbort().ShouldBeTrue();

        (await capture.Completed).ShouldBe(CaptureOutcome.Abandoned);
        mic.TryAbort().ShouldBeFalse();   // nothing left to abort
    }

    // Every capture ends once, whoever ends it: somebody waits on each, and a capture nothing feeds any
    // more never ends of itself.
    [Fact]
    public async Task Open_OverAnOpenCapture_EndsTheOneItTakesOver()
    {
        var gates = Gates();
        var mic = NewMic(gates);
        var replaced = Open(mic, gates);

        var live = Open(mic, gates);

        // Abandoned, as one arbitration takes is: whoever waits on it writes nothing to a satellite that is
        // now streaming for somebody else.
        (await replaced.Completed.WaitAsync(_patience)).ShouldBe(CaptureOutcome.Abandoned);
        live.Completed.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task Close_ACaptureStillListening_EndsIt()
    {
        var gates = Gates();
        var mic = NewMic(gates);
        var capture = Open(mic, gates);

        mic.Close(capture);

        (await capture.Completed.WaitAsync(_patience)).ShouldBe(CaptureOutcome.Abandoned);
    }

    [Fact]
    public async Task Disconnect_ACaptureIsOpen_LosesIt()
    {
        var gates = Gates();
        var mic = NewMic(gates);
        var capture = Open(mic, gates);

        mic.Disconnect();

        (await capture.Completed.WaitAsync(_patience)).ShouldBe(CaptureOutcome.Lost);
    }

    // A satellite that ended its stream without a word, or whose frames stopped on a link that is up: the
    // capture's own time stands still with them, so the clock is what ends it.
    [Fact]
    public async Task ACaptureWhoseSatelliteStopsSending_IsLost()
    {
        var clock = new ArmedClock();
        var gates = Gates();
        var mic = NewMic(gates, clock);
        var capture = Open(mic, gates);
        Feed(mic, 90, times: 1);

        await clock.AdvancePastAsync(Microphone.FrameGap);

        (await capture.Completed.WaitAsync(_patience)).ShouldBe(CaptureOutcome.Lost);
        capture.Stats.EndReason.ShouldBe("frames_stopped");
    }

    [Fact]
    public async Task ACaptureStillBeingFed_IsNotLost()
    {
        var clock = new ArmedClock();
        var gates = Gates();
        var mic = NewMic(gates, clock);
        var capture = Open(mic, gates);
        await clock.WaitForLiveAsync(Microphone.FrameGap);
        var second = TimeSpan.FromSeconds(1);

        clock.Advance(second);
        Feed(mic, 90, times: 1);
        clock.Advance(Microphone.FrameGap - second);

        // Looked at again a gap after the last frame, and not before.
        await clock.WaitForLiveAsync(second);
        capture.Completed.IsCompleted.ShouldBeFalse();
        clock.Advance(second);
        (await capture.Completed.WaitAsync(_patience)).ShouldBe(CaptureOutcome.Lost);
    }

    [Fact]
    public void IsStreaming_IsWhetherTheSatelliteIsSending_AndNotWhetherAnybodyListens()
    {
        var clock = new ArmedClock();
        var mic = NewMic(Gates(), clock);
        mic.IsStreaming.ShouldBeFalse();

        Feed(mic, 90, times: 1);
        mic.IsStreaming.ShouldBeTrue();

        // It said so itself.
        mic.ForceEnd();
        mic.IsStreaming.ShouldBeFalse();

        // It said nothing, and its frames stopped.
        Feed(mic, 90, times: 1);
        clock.Advance(Microphone.FrameGap);
        mic.IsStreaming.ShouldBeFalse();

        Feed(mic, 90, times: 1);
        mic.Disconnect();
        mic.IsStreaming.ShouldBeFalse();
    }

    // The link drops while a question is still being said: its listening opens on a satellite that is gone.
    [Fact]
    public async Task Open_OnceTheLinkIsGone_IsLostAtOnce()
    {
        var gates = Gates();
        var mic = NewMic(gates);
        mic.Disconnect();

        var capture = Open(mic, gates);

        (await capture.Completed.WaitAsync(_patience)).ShouldBe(CaptureOutcome.Lost);
    }
}
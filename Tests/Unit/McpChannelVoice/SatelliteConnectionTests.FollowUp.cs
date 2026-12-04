using McpChannelVoice.Settings;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// The wake-free follow-up window opened once a reply has been spoken.
public partial class SatelliteConnectionTests
{
    // The earcon tells the user the mic is open, so the mic waits on the earcon job's outcome.
    [Fact]
    public async Task FollowUp_ChimeEnabled_OpensTheMicOnlyAfterTheEarconReachedTheSatellite()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var h = new Harness
        {
            Voice = new VoiceSettings
            {
                AgentId = "mycroft",
                FollowUp = new FollowUpSettings
                { Enabled = true, Chime = true, PlaybackTailMs = 0, WindowMs = 800 }
            }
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

        // The earcon is the audio at the satellite's fixed sink rate.
        h.WrittenOfType("audio-start")
            .Any(e => e.Data["rate"]!.GetValue<int>() == 22_050).ShouldBeTrue();
        h.WrittenOfType("audio-stop").ShouldNotBeEmpty();

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task FollowUp_Enabled_DispatchesFollowUpWithoutSecondWake()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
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
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);

        // First utterance dispatched -> simulate the agent's spoken reply so the follow-up opens.
        await h.Emitter.ReceivedAtLeastAsync(1, TimeSpan.FromSeconds(10), cts.Token);
        h.WrittenOfType("transcript").ShouldBeEmpty(); // transcript deferred (no re-arm yet)
        SpeakOneReplySegment(connection.Session);

        // Each capture has its own gate, so the follow-up needs its own leading silent chunk.
        await UntilAsync(() => connection.Mic.IsOpen, TimeSpan.FromSeconds(10));
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);

        await h.Emitter.ReceivedAtLeastAsync(2, TimeSpan.FromSeconds(15), cts.Token);
        h.Emitter.Received().Count.ShouldBe(2);

        await StopAsync(run, cts);
    }

    [Fact]
    public async Task FollowUp_Silence_ReArmsSatelliteWithClosingTranscript()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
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
        h.SendAudio(0, 1);
        h.SendAudio(8000, 4);
        h.SendAudio(0, 6);

        await h.Emitter.ReceivedAtLeastAsync(1, TimeSpan.FromSeconds(10), cts.Token);
        h.WrittenOfType("transcript").ShouldBeEmpty();
        SpeakOneReplySegment(connection.Session);

        // 1.2 s of silence exceeds the 800 ms no-speech window.
        await UntilAsync(() => connection.Mic.IsOpen, TimeSpan.FromSeconds(10));
        h.SendAudio(0, 12);

        await UntilAsync(() => h.WrittenOfType("transcript").Count > 0, TimeSpan.FromSeconds(15));
        h.WrittenOfType("transcript")[0].Data["text"]!.GetValue<string>().ShouldBe("");
        h.Emitter.Received().Count.ShouldBe(1); // the silent follow-up was never dispatched

        await StopAsync(run, cts);
    }
}
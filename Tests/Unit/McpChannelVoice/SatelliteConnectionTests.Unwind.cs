using System.Runtime.CompilerServices;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Services.WyomingProtocol;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// A link that drops or faults: what the unwind releases, and every playback job it settles.
public partial class SatelliteConnectionTests
{
    // The split unwind (.claude/rules/voice.md): the playback loop can park writing to the dead socket.
    [Fact]
    public async Task Unwind_PlaybackStillDraining_ArbiterRegistrationIsAlreadyReleased()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = new Harness();
        h.WriteHook = async (evt, _) =>
        {
            if (evt.Type != "audio-chunk")
            {
                return;
            }
            writeStarted.TrySetResult();
            await parked.Task;
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        await UntilAsync(() => h.Arbiter.IsRegistered("kitchen-01"), TimeSpan.FromSeconds(5));
        connection.Session.Playback.Enqueue(
            new PlaybackJob(
                Label: "reply",
                Kind: PlaybackKind.Reply,
                Priority: AnnouncePriority.Normal,
                Audio: OneChunk()));
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);

        h.DropLink();

        // The write is still parked, so the drain cannot have got past it.
        await UntilAsync(() => !h.Arbiter.IsRegistered("kitchen-01"), TimeSpan.FromSeconds(5));
        run.IsCompleted.ShouldBeFalse();

        parked.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        h.Sessions.Get("kitchen-01").ShouldBeNull();
        connection.Session.ControlWriter.ShouldBeNull();
    }

    // A question asked mid-turn waits on the microphone alone, and nothing feeds one whose link is gone. It
    // is told at once, not once a playback loop parked on the dead socket has let go.
    [Fact]
    public async Task Unwind_PlaybackStillDraining_WhatTheMicrophoneWasHearingIsAlreadyLost()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = new Harness();
        h.WriteHook = async (evt, _) =>
        {
            if (evt.Type != "audio-chunk")
            {
                return;
            }
            writeStarted.TrySetResult();
            await parked.Task;
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);
        var listening = connection.Mic.Open(
            new SilenceGateFactory(h.Voice, h.Wyoming, TimeProvider.System).Create("kitchen-01", h.Config));
        connection.Session.Playback.Enqueue(PlaybackFakes.Job("reply", PlaybackKind.Reply));
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);

        h.DropLink();

        (await listening.Completed.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(CaptureOutcome.Lost);
        run.IsCompleted.ShouldBeFalse();

        parked.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Every job settles, so a waiting producer needs no token to avoid waiting forever.
    [Fact]
    public async Task Unwind_TornDownMidPlayback_DiscardsTheInFlightJobAndEverythingQueuedBehindIt()
    {
        using var link = new CancellationTokenSource();
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = new Harness();
        h.WriteHook = (evt, _) =>
        {
            if (evt.Type == "audio-chunk")
            {
                writeStarted.TrySetResult();
            }
            return Task.CompletedTask;
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, link.Token);

        await UntilAsync(() => h.Arbiter.IsRegistered("kitchen-01"), TimeSpan.FromSeconds(5));
        var playing = connection.Session.Playback.Enqueue(
            new PlaybackJob(
                Label: "reply-1",
                Kind: PlaybackKind.Reply,
                Priority: AnnouncePriority.Normal,
                Audio: NeverEndingChunks()));
        var queuedBehind = connection.Session.Playback.Enqueue(
            new PlaybackJob(
                Label: "reply-2",
                Kind: PlaybackKind.Reply,
                Priority: AnnouncePriority.Normal,
                Audio: OneChunk()));
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Torn down with one job mid-audio and one behind it: the loop reaches no terminal path for either.
        await StopAsync(run, link);

        (await playing.Completed.WaitAsync(TimeSpan.FromSeconds(5)))
            .Kind.ShouldBe(PlaybackOutcomeKind.Discarded);
        (await queuedBehind.Completed.WaitAsync(TimeSpan.FromSeconds(5)))
            .Kind.ShouldBe(PlaybackOutcomeKind.Discarded);
    }

    // The run token is not cancelled, so the loop is still alive when the drain closes the queue:
    // queued jobs are discarded, never played into the dead socket to fail with a TtsError each.
    [Fact]
    public async Task Unwind_LinkDroppedMidPlayback_DiscardsTheQueuedJobsInsteadOfPlayingThemToFailure()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var h = new Harness();
        h.WriteHook = async (evt, _) =>
        {
            if (evt.Type != "audio-chunk")
            {
                return;
            }
            writeStarted.TrySetResult();
            await parked.Task;
        };
        var connection = h.Build();
        var run = connection.RunAsync(h.Events, cts.Token);

        await UntilAsync(() => h.Arbiter.IsRegistered("kitchen-01"), TimeSpan.FromSeconds(5));
        var playing = connection.Session.Playback.Enqueue(
            new PlaybackJob(
                Label: "reply-1",
                Kind: PlaybackKind.Reply,
                Priority: AnnouncePriority.Normal,
                Audio: OneChunk()));
        var queuedBehind = connection.Session.Playback.Enqueue(
            new PlaybackJob(
                Label: "reply-2",
                Kind: PlaybackKind.Reply,
                Priority: AnnouncePriority.Normal,
                Audio: OneChunk()));
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);

        h.DropLink();
        await UntilAsync(() => !h.Arbiter.IsRegistered("kitchen-01"), TimeSpan.FromSeconds(5));
        parked.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        (await playing.Completed.WaitAsync(TimeSpan.FromSeconds(5)))
            .Kind.ShouldBe(PlaybackOutcomeKind.Drained);
        (await queuedBehind.Completed.WaitAsync(TimeSpan.FromSeconds(5)))
            .Kind.ShouldBe(PlaybackOutcomeKind.Discarded);
        h.WrittenOfType("audio-chunk").Count.ShouldBe(1);
        h.PublishedOf(VoiceMetric.TtsError).ShouldBeEmpty();
    }

    // The host's reconnect loop is built on the run throwing; a quiet return would read as still connected.
    [Fact]
    public async Task Run_InboundStreamFaults_ThrowsSoTheReconnectLoopRetries()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var h = new Harness();
        var connection = h.Build();

        var run = connection.RunAsync(Failing(), cts.Token);

        await Should.ThrowAsync<IOException>(() => run);
        h.Sessions.Get("kitchen-01").ShouldBeNull();
        h.Arbiter.IsRegistered("kitchen-01").ShouldBeFalse();
    }

    private static async IAsyncEnumerable<WyomingEvent> Failing()
    {
        await Task.Yield();
        throw new IOException("satellite connection dropped");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    // Audio that never ends on its own, so the job is still in flight when the link drops.
    private static async IAsyncEnumerable<AudioChunk> NeverEndingChunks(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        while (true)
        {
            yield return new AudioChunk
            {
                Data = Pcm(1000),
                Format = new AudioFormat { SampleRateHz = 22_050, SampleWidthBytes = 2, Channels = 1 }
            };
            await Task.Delay(50, ct);
        }
    }

    private static async IAsyncEnumerable<AudioChunk> OneChunk()
    {
        await Task.Yield();
        yield return new AudioChunk
        {
            Data = Pcm(1000),
            Format = new AudioFormat { SampleRateHz = 22_050, SampleWidthBytes = 2, Channels = 1 }
        };
    }
}
using Domain.DTOs;
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// nabu says a one-word acknowledgement ("Buscando.") before slow tool work; the first tool call of a
// turn flushes and speaks it, so it covers the wait instead of arriving glued to the answer.
public partial class ReplySpeakerTests
{
    [Fact]
    public async Task AToolCall_SpeaksWhatWasSaidBeforeIt_WithoutResolvingTheTurn()
    {
        // Settling the turn here would end FollowUpConversation and re-arm the mic before the answer.
        _session.Turn.Reset();
        var turn = _session.Turn.AwaitSpoken();

        Say(_speaker, "Buscando.", ReplyContentType.Text, false);
        CallTool(_speaker);

        _tts.Verify(t => t.SynthesizeAsync("Buscando.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);

        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(
            async (_, _) => { heard.TrySetResult(); await Task.Yield(); }, run.Token);
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await run.StopAsync(pump);

        turn.IsCompleted.ShouldBeFalse(); // the preamble is not the end of the turn
    }

    [Fact]
    public async Task AToolCall_ThenTheAnswer_AreSpokenAsSeparateUtterances()
    {
        // ReplyTextAccumulator concatenates with no separator: one "Buscando.Veintiún grados." otherwise.
        Say(_speaker, "Buscando.", ReplyContentType.Text, false);
        CallTool(_speaker);
        Say(_speaker, "Veintiún grados.", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        _tts.Verify(t => t.SynthesizeAsync("Buscando.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        _tts.Verify(t => t.SynthesizeAsync("Veintiún grados.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void AToolCall_WithNothingSaidBeforeIt_SpeaksNothing()
    {
        CallTool(_speaker);

        _tts.VerifyNoOtherCalls();
    }

    [Fact]
    public void ASecondToolCallOfTheTurn_KeepsMidRunNarrationBufferedForTheAnswer()
    {
        // Mid-run chatter stays with the answer, never a second utterance racing it into the queue.
        _session.Turn.Reset();

        Say(_speaker, "Buscando.", ReplyContentType.Text, false);
        CallTool(_speaker);
        Say(_speaker, "Ahora miro el termostato.", ReplyContentType.Text, false);
        CallTool(_speaker);

        _tts.Verify(t => t.SynthesizeAsync("Ahora miro el termostato.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // The queue reads the kind for its depth allowance and routing. The per-job error hook is the one place
    // it hands the job itself back, so a throwing synthesis is how the kind is observed.
    [Fact]
    public async Task AToolCall_SpeaksWhatWasSaidBeforeIt_UnderItsOwnPlaybackKind()
    {
        _tts.Setup(t => t.SynthesizeAsync("Buscando.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ThrowingAudio());
        Say(_speaker, "Buscando.", ReplyContentType.Text, false);
        CallTool(_speaker);

        var failed = new TaskCompletionSource<PlaybackJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(
            new PlaybackSink(
                (_, _) => Task.CompletedTask,
                OnError: (job, _) =>
                {
                    failed.TrySetResult(job);
                    return Task.CompletedTask;
                }),
            run.Token);

        (await failed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Kind.ShouldBe(PlaybackKind.Preamble);
        await run.StopAsync(pump);
    }

    // What a call is and what it answered are JSON for a channel that draws them.
    [Theory]
    [InlineData(ReplyContentType.ToolCall)]
    [InlineData(ReplyContentType.ToolResult)]
    public void AToolCallAndItsAnswer_AreNeverReadOut(ReplyContentType kind)
    {
        _session.Turn.Reset();

        Say(_speaker, ToolCall, kind, false);
        Say(_speaker, "Veintiún grados.", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        Spoken().ShouldBe(["Veintiún grados."]);
    }

    // The hub gave turn one up and the person has moved on: a call it still makes cues nothing, and leaves
    // the turn in flight its own cue and its own words.
    [Fact]
    public void AnAbandonedTurnsToolCall_SpeaksNothing_AndLeavesTheTurnInFlightItsCue()
    {
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-2");
        SayFor("turn-2", "Buscando.", ReplyContentType.Text, false);

        SayFor("turn-1", ToolCall, ReplyContentType.ToolCall, false);
        Spoken().ShouldBeEmpty();

        SayFor("turn-2", ToolCall, ReplyContentType.ToolCall, false);
        Spoken().ShouldBe(["Buscando."]);
    }

    // A timer's own turn is said whole when it ends, and its calls are no cue to the person's.
    [Fact]
    public void AnAnnouncementsToolCall_SpeaksNothingOfTheTurnInFlight_AndIsNotReadOut()
    {
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        SayFor("turn-1", "Buscando.", ReplyContentType.Text, false);

        SayFor("sched-turn", "Miro el horno. ", ReplyContentType.Text, false, agentInitiated: true);
        SayFor("sched-turn", ToolCall, ReplyContentType.ToolCall, false, agentInitiated: true);
        Spoken().ShouldBeEmpty();

        SayFor("sched-turn", "Está listo.", ReplyContentType.Text, false, agentInitiated: true);
        SayFor("sched-turn", "", ReplyContentType.StreamComplete, true, agentInitiated: true);
        SayFor("turn-1", ToolCall, ReplyContentType.ToolCall, false);
        Spoken().ShouldBe(["Miro el horno. Está listo.", "Buscando."]);
    }

    private IReadOnlyList<string> Spoken() =>
        [.. _tts.Invocations.Select(i => (string)i.Arguments[0]!)];
}
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.Voice;
using McpChannelVoice.Services;
using McpChannelVoice.Settings;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// Which turn a reply answers, by its turn key: the turn in flight, another turn's agent-initiated
// delivery, another user turn's abandoned answer, or no key. Each asserts what a caller observes (the
// turn settling, what reached the synthesizer), never the speaker's bookkeeping.
public partial class ReplySpeakerTests
{
    [Fact]
    public async Task SpeakUtteranceReply_AStreamThatNeverEndedAndTheSatelliteRedialled_StillSettlesTheNewTurn()
    {
        // A redial builds a fresh, never-dispatched turn for the same conversation (the mapping
        // outlives the connection). The rest of the answer names the discarded turn; it is still the
        // one the user is waiting for, so it is adopted and spoken.
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        SayFor("turn-1", "", ReplyContentType.Reasoning, false); // the answer is still being written

        _sessions.Register(new SatelliteSession("kitchen-01", _session.Config));
        var session = _sessions.Get("kitchen-01")!;
        var turn = session.Turn.AwaitSpoken();

        SayFor("turn-1", "hola mundo", ReplyContentType.Text, false);
        SayFor("turn-1", "", ReplyContentType.StreamComplete, true);

        using var run = new CancellationTokenSource();
        var pump = session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);

        var spoke = await turn.WaitAsync(TimeSpan.FromSeconds(2));
        await run.StopAsync(pump);

        spoke.ShouldBeTrue();
        _tts.Verify(t => t.SynthesizeAsync(
            "hola mundo", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SpeakUtteranceReply_KeyMatchesTheTurnInFlight_SpeaksItAndSettlesTheTurn()
    {
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        var turn = _session.Turn.AwaitSpoken();

        SayFor("turn-1", "Veintiún grados.", ReplyContentType.Text, false);
        SayFor("turn-1", "", ReplyContentType.StreamComplete, true);

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);

        var spoke = await turn.WaitAsync(TimeSpan.FromSeconds(2));
        await run.StopAsync(pump);

        spoke.ShouldBeTrue();
        _tts.Verify(t => t.SynthesizeAsync(
            "Veintiún grados.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SpeakUtteranceReply_AnotherTurnsAgentInitiatedDelivery_IsSpokenAndLeavesTheTurnOutstanding()
    {
        // A timer landing mid-conversation interrupts and nothing more: the user keeps their follow-up window.
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        var turn = _session.Turn.AwaitSpoken();

        SayFor("sched-turn", "Han pasado diez minutos.", ReplyContentType.Text, false, agentInitiated: true);
        SayFor("sched-turn", "", ReplyContentType.StreamComplete, true, agentInitiated: true);

        _tts.Verify(t => t.SynthesizeAsync(
            "Han pasado diez minutos.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);

        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(
            async (_, _) => { heard.TrySetResult(); await Task.Yield(); }, run.Token);
        await heard.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await run.StopAsync(pump);

        turn.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task SpeakUtteranceReply_AnotherUserTurnsAbandonedAnswer_IsDiscardedAndAppendsNothing()
    {
        // The hub gave turn one up at the reply timeout and the user has moved on.
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-2");
        var turn = _session.Turn.AwaitSpoken();

        SayFor("turn-1", "Respuesta a la pregunta anterior.", ReplyContentType.Text, false);
        SayFor("turn-1", "", ReplyContentType.StreamComplete, true);

        _tts.VerifyNoOtherCalls();
        _accumulator.Flush(_conversationId).ShouldBeEmpty();

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);
        await run.StopAsync(pump);

        turn.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task SpeakUtteranceReply_NoKeyAtAll_IsTreatedAsThisTurnsAndPublishesAnError()
    {
        // Only a broken echo gets here: the fallback keeps the house answering, the error makes the
        // breakage visible.
        var errors = new List<ErrorEvent>();
        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>()))
            .Callback<MetricEvent>(e =>
            {
                if (e is ErrorEvent error)
                {
                    lock (errors)
                    { errors.Add(error); }
                }
            });
        var speaker = Speaker(new VoiceSettings(), metrics.Object);

        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        var turn = _session.Turn.AwaitSpoken();

        speaker.SpeakUtteranceReply(_session, new SendReplyParams
        {
            ConversationId = _conversationId,
            Content = "Veintiún grados.",
            ContentType = ReplyContentType.Text,
            IsComplete = true
        });

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);

        var spoke = await turn.WaitAsync(TimeSpan.FromSeconds(2));
        await run.StopAsync(pump);

        spoke.ShouldBeTrue();
        errors.ShouldContain(e => e.Service == "voice" && e.ErrorType == "ReplyWithoutTurnKey");
    }

    [Fact]
    public async Task SpeakUtteranceReply_TheSatelliteRedialledMidAnswer_SettlesItsNextTurnRightAway()
    {
        // The failure the key exists for: the abandoned answer's late completion names its own turn
        // and is dropped, instead of the new turn waiting out the ~120 s reply timeout with the mic shut.
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        SayFor("turn-1", "Respuesta interrumpida.", ReplyContentType.Text, false);

        _sessions.Register(new SatelliteSession("kitchen-01", _session.Config));
        var session = _sessions.Get("kitchen-01")!;
        session.Turn.Reset();
        session.Turn.StampTurnKey("turn-2");
        // What dispatching the next transcript does: the abandoned run may never send another chunk.
        _accumulator.Flush(_conversationId);
        var turn = session.Turn.AwaitSpoken();

        SayFor("turn-1", "", ReplyContentType.StreamComplete, true);

        SayFor("turn-2", "Veintiún grados.", ReplyContentType.Text, false);
        SayFor("turn-2", "", ReplyContentType.StreamComplete, true);

        using var run = new CancellationTokenSource();
        var pump = session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);

        var spoke = await turn.WaitAsync(TimeSpan.FromSeconds(2));
        await run.StopAsync(pump);

        spoke.ShouldBeTrue();
        _tts.Verify(t => t.SynthesizeAsync(
            It.Is<string>(s => s.Contains("interrumpida")),
            It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void SpeakUtteranceReply_AnAnnouncementStreamThatNeverEnded_LosesItsBufferWithTheConversation()
    {
        // An announcement buffers under its own fresh turn key; one whose terminal event never came
        // would leak for the server's lifetime unless teardown takes it with the conversation.
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");

        SayFor("sched-turn", "Han pasado diez minutos", ReplyContentType.Text, false,
            agentInitiated: true);

        var buffer = ReplyTextAccumulator.TurnBuffer(_conversationId, "sched-turn");
        var buffered = _accumulator.Flush(buffer);
        buffered.ShouldBe("Han pasado diez minutos"); // it really is held under the announcement's turn
        _accumulator.PutBack(buffer, buffered);       // and put straight back, still stranded

        _conversationClock.Advance(_conversationLifetime + TimeSpan.FromMinutes(1));

        _accumulator.Flush(buffer).ShouldBeEmpty();
    }

    [Fact]
    public async Task SpeakUtteranceReply_AKeylessAbandonedAnswerCompletes_DoesNotSettleTheTurnInFlight()
    {
        // An agent that predates the turn key sends everything keyless, so Classify falls back to the
        // turn in flight. Turn one's late end settling turn two would chime over its answer and
        // reopen the mic: a stream's end settles only the turn it opened against.
        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-1");
        SayFor(null, "La respuesta a la primera pregunta.", ReplyContentType.Text, false);

        _session.Turn.Reset();
        _session.Turn.StampTurnKey("turn-2");
        _accumulator.Flush(_conversationId); // what dispatching the next transcript does
        var turn = _session.Turn.AwaitSpoken();

        SayFor(null, "", ReplyContentType.StreamComplete, true); // turn one's answer finally reports

        turn.IsCompleted.ShouldBeFalse();

        // The guard does not wedge the mic: turn two's own keyless answer still settles it.
        SayFor(null, "Veintiún grados.", ReplyContentType.Text, false);
        SayFor(null, "", ReplyContentType.StreamComplete, true);

        using var run = new CancellationTokenSource();
        var pump = _session.Playback.RunAsync(async (_, _) => await Task.Yield(), run.Token);

        (await turn.WaitAsync(TimeSpan.FromSeconds(2))).ShouldBeTrue();
        await run.StopAsync(pump);
    }
}
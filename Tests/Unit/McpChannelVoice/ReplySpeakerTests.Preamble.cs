using Domain.DTOs;
using Domain.DTOs.Voice;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelVoice;

// nabu says a one-word acknowledgement ("Buscando.") before slow tool work; the first tool call of a
// turn flushes and speaks it, so it covers the wait instead of arriving glued to the answer.
public partial class ReplySpeakerTests
{
    [Fact]
    public async Task SpeakPreamble_SpeaksBufferedTextWithoutResolvingTheTurn()
    {
        // Settling the turn here would end FollowUpConversation and re-arm the mic before the answer.
        _session.Turn.Reset();
        var turn = _session.Turn.AwaitSpoken();

        Say(_speaker, "Buscando.", ReplyContentType.Text, false);
        Preamble(_speaker);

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
    public async Task SpeakPreamble_ThenAnswer_SpeaksThemAsSeparateUtterances()
    {
        // ReplyTextAccumulator concatenates with no separator: one "Buscando.Veintiún grados." otherwise.
        Say(_speaker, "Buscando.", ReplyContentType.Text, false);
        Preamble(_speaker);
        Say(_speaker, "Veintiún grados.", ReplyContentType.Text, false);
        Say(_speaker, "", ReplyContentType.StreamComplete, true);

        _tts.Verify(t => t.SynthesizeAsync("Buscando.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
        _tts.Verify(t => t.SynthesizeAsync("Veintiún grados.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void SpeakPreamble_NothingBuffered_SpeaksNothing()
    {
        Preamble(_speaker);

        _tts.VerifyNoOtherCalls();
    }

    [Fact]
    public void SpeakPreamble_SecondClaimOfTheTurn_KeepsMidRunNarrationBufferedForTheAnswer()
    {
        // Mid-run chatter stays with the answer, never a second utterance racing it into the queue.
        _session.Turn.Reset();

        Say(_speaker, "Buscando.", ReplyContentType.Text, false);
        Preamble(_speaker);
        Say(_speaker, "Ahora miro el termostato.", ReplyContentType.Text, false);
        Preamble(_speaker);

        _tts.Verify(t => t.SynthesizeAsync("Ahora miro el termostato.", It.IsAny<SynthesisOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
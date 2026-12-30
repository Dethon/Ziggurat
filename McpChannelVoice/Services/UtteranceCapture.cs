using System.Threading.Channels;
using Domain.DTOs.Voice;
using Infrastructure.Voice.Endpointing;
using McpChannelVoice.Services.WyomingProtocol;

namespace McpChannelVoice.Services;

public enum CaptureOutcome
{
    Ended,
    NoSpeech,
    // Given up by whoever opened it, or taken from them: by the arbiter, or by another capture opened on
    // the same microphone. Whoever took it owns the satellite's stream, so its owner writes nothing.
    Abandoned,
    // The satellite stopped sending: nothing more will be heard on it.
    Lost
}

// Audio-level facts about one capture, published on UtteranceTranscribed metrics so the
// RMS/min-speech entry bar and the adaptive-floor margins can be tuned from real data
// instead of guesswork.
// MeasuredFloorRms is the gate's own reading of the background before the remembered room level
// caps it (FloorRms is what the gate actually used). It is what RoomNoiseMemory learns from, so a
// remembered level is never re-derived from itself.
public readonly record struct CaptureStats(
    double PeakRms, double FloorRms, long SpeechMs, string? EndReason, double TrailingRms = 0,
    long TrailingSilenceMs = 0, double MeasuredFloorRms = 0)
{
    // The end reason where the satellite ended its own stream; the gate names its own.
    public const string Forced = "forced";
}

// A pause in an open capture's speech, long enough that the gate may yet end the utterance on it:
// the audio up to that moment and the gate's statistics as they stood. Compared by identity — a
// capture ends "on" a pause only if no speech arrived after this very one was taken.
public sealed class CapturePause(IReadOnlyList<AudioChunk> audio, CaptureStats stats)
{
    public IReadOnlyList<AudioChunk> Audio { get; } = audio;
    public CaptureStats Stats { get; } = stats;

    // The audio as it will stand if the gate ends the utterance on this pause, having waited out this much
    // silence in all: the pause's own, repeated for what is still to come. A speaker's score depends on how
    // much silence follows the speech — 800 ms less of it scored everybody higher, strangers too, by 0.03
    // and up to 0.10 — so a check made at the pause is given what the whole capture would have been.
    public IReadOnlyList<AudioChunk> EndedAfter(TimeSpan trailingSilence)
    {
        var heard = TimeSpan.FromMilliseconds(Stats.TrailingSilenceMs);
        var missing = trailingSilence - heard;
        if (heard <= TimeSpan.Zero || missing <= TimeSpan.Zero)
        {
            return Audio;
        }

        var silence = Lasting(Audio.Reverse(), heard).Reverse().ToList();
        var repeats = (int)Math.Ceiling(missing / heard);
        return [.. Audio, .. Lasting(Enumerable.Repeat(silence, repeats).SelectMany(s => s), missing)];
    }

    // The first of the chunks that last this long between them.
    private static IEnumerable<AudioChunk> Lasting(IEnumerable<AudioChunk> chunks, TimeSpan span)
    {
        var lasted = TimeSpan.Zero;
        foreach (var chunk in chunks)
        {
            if (lasted >= span)
            {
                yield break;
            }

            yield return chunk;
            lasted += chunk.Duration;
        }
    }
}

// Told, on the Wyoming read loop, when an open capture's speech has paused for PauseAfter and when
// it resumes, and, by whoever ends it, when the capture ended in a pause without ending the utterance
// (no speech, arbitration, an early reject, the link gone) so nothing will come to claim it. None may
// wait.
public interface ICapturePauseListener
{
    TimeSpan PauseAfter { get; }
    void Paused(CapturePause pause);
    void Resumed(CapturePause pause);
    void Dropped(CapturePause pause);
}

// One bounded mic capture over the held-open Wyoming stream. The read loop pushes audio
// via Feed (single-threaded); the gate decides when speech ends (Ended) or the no-speech
// window expires (NoSpeech). Completed settles exactly once; Audio replays the buffered chunks.
// Its time is the audio it is fed, so of itself it never ends once nothing feeds it: the microphone
// that opened it is what ends it then (Abort, Lose).
public sealed class UtteranceCapture(
    SilenceGate gate, ChunkHistory? history = null, ICapturePauseListener? pauses = null)
{
    private CapturePause? _pause;

    private readonly Channel<AudioChunk> _chunks = Channel.CreateUnbounded<AudioChunk>();
    private readonly TaskCompletionSource<CaptureOutcome> _done =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Claimed by the one end that wins; the read loop, the arbiter and the microphone all try.
    private bool _ended;
    // Why it ended, where the gate is not what ended it.
    private string? _cutOffBy;
    private readonly List<AudioChunk> _audio = [];

    public Task<CaptureOutcome> Completed => _done.Task;

    public IAsyncEnumerable<AudioChunk> Audio => _chunks.Reader.ReadAllAsync();

    public ChunkHistory? History => history;

    // The pause the capture is in, if it is in one. Once the capture has ended it no longer moves,
    // so after an end it names the pause the utterance ended on (null when speech never paused for
    // the listener's mark, or there is no listener).
    public CapturePause? Pause => Volatile.Read(ref _pause);

    // The full continuous capture — every fed chunk, buffered so the speaker verifier embeds
    // enrollment-matching continuous audio (silence-cut speech-only fragments collapse CAM++
    // similarity). Returned as a snapshot under lock: the early-close check reads it mid-capture
    // on the conversation task while Feed appends on the Wyoming read loop.
    public IReadOnlyList<AudioChunk> BufferedAudio
    {
        get { lock (_audio) { return _audio.ToArray(); } }
    }

    public CaptureStats Stats => new(
        gate.PeakRms,
        gate.FloorRms,
        (long)gate.SpeechElapsed.TotalMilliseconds,
        _cutOffBy ?? gate.EndReason,
        gate.TrailingRms,
        (long)gate.TrailingSilence.TotalMilliseconds,
        gate.MeasuredFloorRms);

    public void Feed(AudioChunk chunk)
    {
        var decision = gate.Process(
            chunk.Data.Span, chunk.Format.SampleRateHz, chunk.Format.SampleWidthBytes, chunk.Format.Channels);
        history?.Record(gate.LastChunkRms, gate.LastChunkWasSpeech);
        lock (_audio)
        {
            _audio.Add(chunk);
        }
        _chunks.Writer.TryWrite(chunk);
        TrackPause();

        switch (decision)
        {
            case SilenceGate.Decision.EndUtterance:
                End(CaptureOutcome.Ended);
                break;
            case SilenceGate.Decision.NoSpeech:
                End(CaptureOutcome.NoSpeech);
                break;
        }
    }

    // Ahead of the terminal decision on purpose: the chunk that ends the capture must not move the
    // pause, and nothing after the end may either (frames keep arriving until the satellite is told).
    private void TrackPause()
    {
        if (pauses is null || Volatile.Read(ref _ended))
        {
            return;
        }

        if (gate.LastChunkWasSpeech)
        {
            if (Interlocked.Exchange(ref _pause, null) is { } resumed)
            {
                pauses.Resumed(resumed);
            }
            return;
        }

        if (_pause is null && gate.HasEndableSpeech && gate.TrailingSilence >= pauses.PauseAfter)
        {
            var pause = new CapturePause(BufferedAudio, Stats);
            Volatile.Write(ref _pause, pause);
            pauses.Paused(pause);
        }
    }

    // Taken from whoever opened it, or given up by them: settled as Abandoned, so the conversation loop
    // exits without dispatching and without its own wire write (the arbiter owns the pause). Returns
    // false when the capture already ended naturally — the caller must then leave the turn alone.
    public bool Abort() => End(CaptureOutcome.Abandoned);

    // Nothing more will come: the satellite's link is gone, or it stopped sending.
    public bool Lose(string? because = null) => End(CaptureOutcome.Lost, because);

    // The satellite ended its own stream. A late audio-stop never relabels a natural end.
    public void ForceEnd() => End(CaptureOutcome.Ended, CaptureStats.Forced);

    private bool End(CaptureOutcome outcome, string? cutOffBy = null)
    {
        if (Interlocked.Exchange(ref _ended, true))
        {
            return false;
        }

        // All in place before Completed is: whoever waits on it reads the audio, the reason and the pause next.
        _cutOffBy = cutOffBy;
        _chunks.Writer.TryComplete();
        // Only an utterance that ended goes on to be transcribed and claim its pause's decode.
        if (outcome != CaptureOutcome.Ended && Pause is { } pause)
        {
            pauses?.Dropped(pause);
        }

        _done.SetResult(outcome);
        return true;
    }
}
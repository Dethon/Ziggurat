using System.Diagnostics;
using Domain.Contracts;
using Domain.DTOs.Voice;
using McpChannelVoice.Services.Verification;

namespace McpChannelVoice.Services;

// One satellite's head start on a turn: when a turn capture's speech pauses past the mark, the audio so
// far is decoded, and its speaker checked, while the gate is still waiting out its trailing silence. If
// the capture then ends on that same pause the turn takes both (Claim); speech resuming, a newer pause or
// a claim for another pause throws them away. At most one attempt is in flight — the newest pause's —
// because the server decodes one request at a time and a stale one only delays the next.
//
// Nothing an attempt does is visible until a turn takes it: it publishes no transcript and no TSE or
// verification event, and its decode reports itself only as "used" or "discarded" (SpeculativeSttMs).
public sealed class SpeculativeTurn(
    ISpeechToText speechToText,
    TimeSpan pauseAfter,
    Func<CaptureStats, TranscriptionOptions> optionsFor,
    Action<string, long> report,
    Func<CapturePause, CancellationToken, Task<SpeakerVerification>>? checkSpeaker = null) : ICapturePauseListener
{
    private readonly Lock _lock = new();
    private Attempt? _current;

    public TimeSpan PauseAfter => pauseAfter;

    public void Paused(CapturePause pause)
    {
        var started = Attempt.Start(pause, speechToText, optionsFor(pause.Stats), report, checkSpeaker);
        Attempt? replaced;
        lock (_lock)
        {
            replaced = _current;
            _current = started;
        }
        replaced?.Discard();
    }

    public void Resumed(CapturePause pause) => DiscardFor(pause);

    public void Dropped(CapturePause pause) => DiscardFor(pause);

    private void DiscardFor(CapturePause pause)
    {
        Attempt? resumed = null;
        lock (_lock)
        {
            if (_current?.Pause == pause)
            {
                resumed = _current;
                _current = null;
            }
        }
        resumed?.Discard();
    }

    // The attempt for the pause a capture ended on, handed over exactly once. Whatever else was in
    // flight is not this turn's and is thrown away.
    public Attempt? Claim(CapturePause? endedOn)
    {
        Attempt? current;
        lock (_lock)
        {
            current = _current;
            _current = null;
        }

        if (current is not null && endedOn is not null && current.Pause == endedOn)
        {
            return current;
        }
        current?.Discard();
        return null;
    }

    public sealed class Attempt
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Action<string, long> _report;
        private readonly long _startedAt = Stopwatch.GetTimestamp();
        // Null where no speaker is checked.
        private readonly Task<SpeakerVerification>? _speakerCheck;
        private int _settled;
        private long _decodeMs;

        private Attempt(
            CapturePause pause, Action<string, long> report,
            Func<CapturePause, CancellationToken, Task<SpeakerVerification>>? checkSpeaker)
        {
            Pause = pause;
            _report = report;
            _speakerCheck = checkSpeaker is null ? null : Observed(Task.Run(() => checkSpeaker(pause, _cts.Token)));
        }

        public CapturePause Pause { get; }

        private Task<TranscriptionResult> Decode { get; set; } = null!;

        internal static Attempt Start(
            CapturePause pause, ISpeechToText speechToText, TranscriptionOptions options, Action<string, long> report,
            Func<CapturePause, CancellationToken, Task<SpeakerVerification>>? checkSpeaker)
        {
            var attempt = new Attempt(pause, report, checkSpeaker);
            attempt.Decode = Observed(Task.Run(async () =>
            {
                try
                {
                    return await speechToText.TranscribeAsync(Replay(pause.Audio), options, attempt._cts.Token);
                }
                finally
                {
                    Volatile.Write(ref attempt._decodeMs, attempt.ElapsedMs);
                }
            }));
            return attempt;
        }

        // Whose voice it is, or null when nobody was asked or the check failed — the caller then checks the
        // capture the ordinary way.
        public async Task<SpeakerVerification?> CheckedSpeakerAsync(CancellationToken ct)
        {
            if (_speakerCheck is null)
            {
                return null;
            }

            try
            {
                return await _speakerCheck.WaitAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return null;
            }
        }

        // The decode's transcript, or null when it failed — the caller then decodes the capture the
        // ordinary way. A failure is reported as one, never as used.
        public async Task<TranscriptionResult?> UseAsync(CancellationToken ct)
        {
            try
            {
                var result = await Decode.WaitAsync(ct);
                // The decode's own length, not how long the turn waited for it: that is SttLatencyMs.
                Settle("used", Volatile.Read(ref _decodeMs));
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Settle("failed", ElapsedMs);
                return null;
            }
        }

        // A no-op once the attempt was used, so a turn can discard unconditionally on its way out.
        public void Discard()
        {
            // A decode that already finished cost its own length, however long it then sat unclaimed.
            if (Settle("discarded", Decode.IsCompleted ? Volatile.Read(ref _decodeMs) : ElapsedMs))
            {
                _cts.Cancel();
            }
        }

        private long ElapsedMs => (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;

        private bool Settle(string outcome, long durationMs)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0)
            {
                return false;
            }
            _report(outcome, durationMs);
            return true;
        }

        // So that the fault of one that was thrown away never surfaces as an unobserved exception.
        private static Task<T> Observed<T>(Task<T> work)
        {
            _ = work.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return work;
        }

        private static async IAsyncEnumerable<AudioChunk> Replay(IReadOnlyList<AudioChunk> chunks)
        {
            foreach (var chunk in chunks)
            {
                yield return chunk;
            }
            await Task.CompletedTask;
        }
    }
}
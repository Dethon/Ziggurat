using System.Diagnostics;
using Domain.Contracts;
using Domain.DTOs.Voice;

namespace McpChannelVoice.Services;

// One satellite's head start on a turn: when a turn capture's speech pauses past the mark, the audio so
// far is listened to (CaptureListener) and written down while the gate is still waiting out its trailing
// silence. If the capture then ends on that same pause the turn takes both (Claim); speech resuming, a newer
// pause or a claim for another pause throws them away. At most one attempt is in flight — the newest pause's —
// because the server decodes one request at a time and a stale one only delays the next.
//
// The decode starts at once, except where the room is loud: it is then of the voice extracted from it, and waits.
//
// Nothing an attempt does is visible until a turn takes it: it publishes no transcript and no TSE or
// verification event, and its decode reports itself only as "used" or "discarded" (SpeculativeSttMs).
public sealed class SpeculativeTurn(
    ISpeechToText speechToText,
    TimeSpan pauseAfter,
    TranscriptionOptions options,
    Action<string, long> report,
    Func<CapturePause, CancellationToken, Task<HeardCapture>>? listen = null,
    Func<CaptureStats, bool>? isLoud = null) : ICapturePauseListener
{
    private readonly Lock _lock = new();
    private Attempt? _current;

    public TimeSpan PauseAfter => pauseAfter;

    public void Paused(CapturePause pause)
    {
        var started = Attempt.Start(
            pause, speechToText, options, report, listen, decodesWhatWasHeard: isLoud?.Invoke(pause.Stats) ?? false);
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
        // Null where nobody listens for the speaker.
        private readonly Task<HeardCapture>? _heard;
        private int _settled;
        // When the decode began, 0 until it does, and how long it took.
        private long _decodingSince;
        private long _decodeMs;

        private Attempt(
            CapturePause pause, Action<string, long> report,
            Func<CapturePause, CancellationToken, Task<HeardCapture>>? listen)
        {
            Pause = pause;
            _report = report;
            _heard = listen is null ? null : Observed(Task.Run(() => listen(pause, _cts.Token)));
        }

        public CapturePause Pause { get; }

        private Task<TranscriptionResult> Decode { get; set; } = null!;

        internal static Attempt Start(
            CapturePause pause, ISpeechToText speechToText, TranscriptionOptions options, Action<string, long> report,
            Func<CapturePause, CancellationToken, Task<HeardCapture>>? listen, bool decodesWhatWasHeard)
        {
            var attempt = new Attempt(pause, report, listen);
            attempt.Decode = Observed(Task.Run(async () =>
            {
                var extracted = decodesWhatWasHeard && attempt._heard is { } heard ? (await heard).Extracted : null;
                Volatile.Write(ref attempt._decodingSince, Stopwatch.GetTimestamp());
                try
                {
                    return await speechToText.TranscribeAsync(
                        (extracted ?? pause.Audio).ToAsyncEnumerable(), options, attempt._cts.Token);
                }
                finally
                {
                    Volatile.Write(ref attempt._decodeMs, attempt.ElapsedMs);
                }
            }));
            return attempt;
        }

        // Who spoke, or null when nobody was asked or listening failed — the caller then listens to the capture the
        // ordinary way.
        public async Task<HeardCapture?> HeardAsync(CancellationToken ct)
        {
            if (_heard is null)
            {
                return null;
            }

            try
            {
                return await _heard.WaitAsync(ct);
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

        private long ElapsedMs => Volatile.Read(ref _decodingSince) is var since and not 0
            ? (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds
            : 0;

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
    }
}
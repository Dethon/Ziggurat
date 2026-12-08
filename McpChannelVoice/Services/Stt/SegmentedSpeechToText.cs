using Domain.Contracts;
using Domain.DTOs.Voice;
using Infrastructure.Voice.Endpointing;
using McpChannelVoice.Services.WyomingProtocol;
using McpChannelVoice.Settings;

namespace McpChannelVoice.Services.Stt;

// Decodes an utterance as it streams: an internal SilenceGate tuned for phrase
// pauses slices the audio at natural silences, each closed phrase is decoded in
// the background via the inner backend, and the segment transcripts are
// concatenated in order. Segments are disjoint in time, so total decode work is
// ~one whole-utterance decode, just overlapped with speech. The single final
// TranscriptionResult is indistinguishable to callers from a batch transcript.
public sealed class SegmentedSpeechToText(
    ISpeechToText inner,
    SegmentedSttConfig config,
    WyomingClientSettings gateSettings,
    ILogger<SegmentedSpeechToText> logger) : ISpeechToText
{
    private sealed record Segment(IReadOnlyList<AudioChunk> Audio, Task<TranscriptionResult> Task);

    public static ISpeechToText Wrap(
        ISpeechToText inner, SegmentedSttConfig config, WyomingClientSettings gateSettings, ILoggerFactory loggers)
    {
        if (!config.Enabled)
        {
            return inner;
        }

        var logger = loggers.CreateLogger<SegmentedSpeechToText>();
        if (config.ChainContext && config.MaxInFlightDecodes > 1)
        {
            logger.LogWarning(
                "Stt.Streaming.ChainContext serializes decodes; MaxInFlightDecodes={MaxInFlight} buys no parallelism",
                config.MaxInFlightDecodes);
        }
        return new SegmentedSpeechToText(inner, config, gateSettings, logger);
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        IAsyncEnumerable<AudioChunk> audio, TranscriptionOptions options, CancellationToken ct)
    {
        var minSpeech = TimeSpan.FromMilliseconds(config.MinSegmentMs);
        var gate = new SilenceGate(
            new AdaptiveLevelTracker(
                config.SilenceRmsThreshold,
                gateSettings.EnterMarginDb,
                gateSettings.ExitMarginDb,
                gateSettings.PeakDropDb,
                TimeSpan.FromMilliseconds(gateSettings.FloorWindowMs)),
            TimeSpan.FromMilliseconds(config.SegmentSilenceMs),
            TimeSpan.MaxValue,
            minSpeech);
        // Not disposed deliberately: a merge-backward re-decode can supersede an
        // in-flight segment decode that is no longer awaited, and that detached task
        // must still Release() safely after this method returns. SemaphoreSlim needs
        // no disposal unless AvailableWaitHandle is used (it isn't).
        var slot = new SemaphoreSlim(Math.Max(1, config.MaxInFlightDecodes));
        var segments = new List<Segment>();
        var all = new List<AudioChunk>();
        var current = new List<AudioChunk>();
        var elapsed = TimeSpan.Zero;
        var firstSplitAfter = TimeSpan.FromMilliseconds(config.FirstSplitAfterMs);

        try
        {
            await foreach (var chunk in audio.WithCancellation(ct))
            {
                all.Add(chunk);
                current.Add(chunk);
                elapsed += ChunkDuration(chunk);
                var decision = gate.Process(chunk.Data.Span, chunk.Format.SampleRateHz,
                    chunk.Format.SampleWidthBytes, chunk.Format.Channels);
                // Ignoring a decision does not disturb the gate: resumed speech resets its
                // trailing-silence run, and continued silence re-raises EndUtterance on the next
                // chunk past the floor.
                if (decision == SilenceGate.Decision.EndUtterance && elapsed >= firstSplitAfter)
                {
                    var closed = current;
                    current = new List<AudioChunk>();
                    gate.Reset();
                    segments.Add(new Segment(closed, StartDecode(closed, options, slot, Previous(segments), ct)));
                }
            }
        }
        catch
        {
            // Audio enumeration aborted (e.g. cancellation): observe the decode tasks already
            // started so a later non-OCE fault doesn't surface as an unobserved TaskException.
            foreach (var seg in segments)
            {
                ObserveAndDiscard(seg.Task);
            }
            throw;
        }

        if (gate.SpeechElapsed > TimeSpan.Zero)
        {
            if (gate.SpeechElapsed >= minSpeech || segments.Count == 0)
            {
                segments.Add(new Segment(current, StartDecode(current, options, slot, Previous(segments), ct)));
            }
            else
            {
                var prev = segments[^1];
                ObserveAndDiscard(prev.Task);
                var merged = prev.Audio.Concat(current).ToList();
                // Chains on the segment BEFORE the one this supersedes: prev's decode is being
                // discarded, so its text is not context for the replacement.
                var beforePrev = segments.Count > 1 ? segments[^2].Task : null;
                segments[^1] = new Segment(merged, StartDecode(merged, options, slot, beforePrev, ct));
            }
        }

        if (segments.Count == 0)
        {
            return new TranscriptionResult { Text = "" };
        }

        try
        {
            var results = new List<TranscriptionResult>(segments.Count);
            foreach (var seg in segments)
            {
                results.Add(await seg.Task);
            }

            var weighted = segments
                .Select((seg, i) => (Weight: Math.Max(DurationSeconds(seg.Audio), 1e-9), Result: results[i]))
                .ToList();

            logger.LogInformation("Segmented STT finalized {Segments} segment(s)", segments.Count);
            return new TranscriptionResult
            {
                Text = string.Join(" ", results
                    .Select(r => r.Text?.Trim())
                    .Where(t => !string.IsNullOrEmpty(t))),
                Language = results.Select(r => r.Language).FirstOrDefault(l => l is not null),
                Confidence = WeightedMean(weighted, r => r.Confidence),
                AvgLogProb = WeightedMean(weighted, r => r.AvgLogProb),
                NoSpeechProb = WeightedMean(weighted, r => r.NoSpeechProb),
                CompressionRatio = results.Max(r => r.CompressionRatio)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Segmented decode failed; falling back to whole-utterance decode");
            foreach (var seg in segments)
            {
                ObserveAndDiscard(seg.Task);
            }
            return await inner.TranscribeAsync(ToAsyncEnumerable(all), options, ct);
        }
    }

    private static Task<TranscriptionResult>? Previous(List<Segment> segments) =>
        segments.Count > 0 ? segments[^1].Task : null;

    private Task<TranscriptionResult> StartDecode(
        IReadOnlyList<AudioChunk> chunks, TranscriptionOptions options, SemaphoreSlim slot,
        Task<TranscriptionResult>? previous, CancellationToken ct) =>
        Task.Run(async () =>
        {
            // Awaited BEFORE the slot is taken: the previous decode may still be holding it, and
            // taking it first would deadlock the chain at MaxInFlightDecodes = 1.
            var prior = config.ChainContext && previous is not null
                ? (await previous).Text
                : null;

            var acquired = false;
            try
            {
                await slot.WaitAsync(ct);
                acquired = true;
                return await inner.TranscribeAsync(
                    ToAsyncEnumerable(chunks), options with { PriorText = prior }, ct);
            }
            finally
            {
                if (acquired)
                {
                    slot.Release();
                }
            }
        }, ct);

    // Segments differ in length, so a plain mean would let a half-second noise segment outvote
    // ten seconds of clean speech (and vice versa). Weight by audio duration; segments that
    // report no value abstain rather than dragging the average (fail-open composition).
    private static double? WeightedMean(
        IReadOnlyList<(double Weight, TranscriptionResult Result)> weighted,
        Func<TranscriptionResult, double?> selector)
    {
        var pairs = weighted
            .Where(w => selector(w.Result) is not null)
            .Select(w => (w.Weight, Value: selector(w.Result)!.Value))
            .ToList();
        return pairs.Count > 0
            ? pairs.Sum(p => p.Weight * p.Value) / pairs.Sum(p => p.Weight)
            : null;
    }

    private static TimeSpan ChunkDuration(AudioChunk chunk)
    {
        var bytesPerSecond =
            chunk.Format.SampleRateHz * chunk.Format.SampleWidthBytes * chunk.Format.Channels;
        return bytesPerSecond == 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds((double)chunk.Data.Length / bytesPerSecond);
    }

    private static double DurationSeconds(IReadOnlyList<AudioChunk> chunks) =>
        chunks.Sum(c =>
        {
            var bytesPerSecond = c.Format.SampleRateHz * c.Format.SampleWidthBytes * c.Format.Channels;
            return bytesPerSecond == 0 ? 0 : (double)c.Data.Length / bytesPerSecond;
        });

    private static void ObserveAndDiscard(Task task) =>
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    private static async IAsyncEnumerable<AudioChunk> ToAsyncEnumerable(IReadOnlyList<AudioChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            yield return chunk;
        }
        await Task.CompletedTask;
    }
}
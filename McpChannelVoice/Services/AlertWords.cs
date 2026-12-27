using Domain.DTOs.Voice;

namespace McpChannelVoice.Services;

// An insistent alert's words: spoken once, and replayed on every satellite and in every round. A round
// starts with its tone, which is made here, and takes the words when they are there, so nothing the
// speech server does or fails to do keeps an alert from being heard. An attempt that failed or came to
// nothing in time is made again by the next round.
public sealed class AlertWords(
    Func<CancellationToken, IAsyncEnumerable<AudioChunk>> speak, TimeProvider time, ILogger logger)
{
    // How long an attempt may take (user's decision, 2026-12-27). Whoever raised the alert waits this
    // long to learn that it rings wordless, inside the 15 s its own call allows.
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private Task<IReadOnlyList<AudioChunk>?>? _attempt;

    // The words as a round will have them, null when they could not be spoken: the attempt under way or
    // that came through, else a new one.
    public Task<IReadOnlyList<AudioChunk>?> Next(CancellationToken alert) =>
        _attempt = _attempt is null or { IsCompletedSuccessfully: true, Result: null } ? SpeakAsync(alert) : _attempt;

    private async Task<IReadOnlyList<AudioChunk>?> SpeakAsync(CancellationToken alert)
    {
        using var patience = new CancellationTokenSource(Patience, time);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(alert, patience.Token);
        try
        {
            var words = new List<AudioChunk>();
            await foreach (var chunk in speak(attempt.Token).WithCancellation(attempt.Token))
            {
                words.Add(chunk);
            }

            return words.Count == 0 ? null : words;
        }
        catch (OperationCanceledException) when (alert.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "An alert's words could not be spoken; this round rings with its tone alone");
            return null;
        }
    }
}
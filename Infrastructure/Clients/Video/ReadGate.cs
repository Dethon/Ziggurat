using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Video;

// What every read of a file the model asked for shares, whatever reads it — ffmpeg for a video or a
// recording, qpdf for a PDF: a few at once across every kind (a video takes a few cores), a private scratch
// directory nothing outlives, the file written there from its mount, and a time budget for pulling and
// reading together. The file is untrusted wherever it came from; what is made of it is the reader's.
public sealed class ReadGate(int maxConcurrent)
{
    private readonly SemaphoreSlim _reading = new(Math.Max(1, maxConcurrent));

    // refused: the reader's own answer for a read that could not happen, worded for the model.
    public async Task<T> RunAsync<T>(
        string kind, int timeoutSeconds, IAsyncEnumerable<ReadOnlyMemory<byte>> source,
        Func<string, string, CancellationToken, Task<T>> read, Func<string, T> refused, ILogger logger,
        CancellationToken ct)
    {
        // A read waiting its turn has not started its time yet.
        await _reading.WaitAsync(ct);
        var work = Path.Combine(Path.GetTempPath(), $"media-read-{Guid.NewGuid():N}");
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                Directory.CreateDirectory(work);
                var original = Path.Combine(work, "original");
                await using (var file = File.Create(original))
                {
                    await foreach (var chunk in source.WithCancellation(budget.Token))
                    {
                        await file.WriteAsync(chunk, budget.Token);
                    }
                }

                return await read(original, work, budget.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return refused(
                    $"Reading the {kind} took longer than this host allows ({timeoutSeconds} seconds), "
                    + "pulling the file and reading it together. Tell the person it could not be read.");
            }
            catch (ReadToolsUnavailableException e)
            {
                logger.LogWarning(e, "A {Kind} could not be read: the tools are unavailable", kind);
                return refused($"This host cannot read a {kind} just now. Say so rather than guessing what it holds.");
            }
            catch (IOException e)
            {
                // The scratch directory could not be written: a full disk, a read-only container.
                logger.LogWarning(e, "A {Kind} could not be read: its scratch copy could not be written", kind);
                return refused($"This host cannot read a {kind} just now. Say so rather than guessing what it holds.");
            }
        }
        finally
        {
            _reading.Release();
            TryDelete(work, logger);
        }
    }

    private static void TryDelete(string work, ILogger logger)
    {
        try
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
        // A file left read-only inside it answers UnauthorizedAccessException rather than an IOException;
        // either is the scratch's to report, never the read's answer to replace.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "A read's scratch directory could not be deleted");
        }
    }
}
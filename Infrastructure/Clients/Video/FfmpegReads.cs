using Domain.Contracts;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Video;

// What every read of a file the model asked for shares, video or recording: a few at once across both
// kinds (each takes a core), a private scratch directory nothing outlives, the file written there from
// its mount, and a time budget for pulling and making together. The file is untrusted wherever it came
// from; what is made of it is the reader's recipe.
public sealed class FfmpegReads(int maxConcurrent)
{
    private readonly SemaphoreSlim _reading = new(Math.Max(1, maxConcurrent));

    public async Task<MediaReading> RunAsync(
        string kind, int timeoutSeconds, IAsyncEnumerable<ReadOnlyMemory<byte>> source,
        Func<string, string, CancellationToken, Task<MediaReading>> read, ILogger logger, CancellationToken ct)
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
                return new MediaReading.Refused(
                    $"Reading the {kind} took longer than this host allows ({timeoutSeconds} seconds), "
                    + "pulling the file and making the stretch together. Tell the person it could not be read.");
            }
            catch (VideoToolsUnavailableException e)
            {
                logger.LogWarning(e, "A {Kind} could not be read: the tools are unavailable", kind);
                return new MediaReading.Refused(
                    $"This host cannot read a {kind} just now. Say so rather than guessing what it holds.");
            }
            catch (IOException e)
            {
                // The scratch directory could not be written: a full disk, a read-only container.
                logger.LogWarning(e, "A {Kind} could not be read: its scratch copy could not be written", kind);
                return new MediaReading.Refused(
                    $"This host cannot read a {kind} just now. Say so rather than guessing what it holds.");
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
        catch (IOException e)
        {
            logger.LogWarning(e, "A read's scratch directory could not be deleted");
        }
    }
}
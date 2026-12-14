using Domain.Contracts;
using Domain.DTOs.FileSystem;

namespace Domain.Tools.FileSystem;

// A mount's file as bytes held whole, for the tools that hand one on rather than read it as text: its
// size asked before any byte, and a pull that stops at a ceiling.
internal static class MountBytes
{
    // The stat is a courtesy asked before the transfer. Any way it cannot answer — an unsupported
    // operation, a wire refusal, a file it does not see, a size it does not report — falls through
    // to the read, whose own errors are the ones that reach the model.
    public static async Task<long?> StatSizeAsync(FileSystemResolution resolution, CancellationToken ct)
    {
        try
        {
            var info = await resolution.Backend.InfoAsync(resolution.RelativePath, ct);
            return info.TryGetValue(out var stat, out _) && stat.Exists ? stat.Size : null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (FileSystemOperationException)
        {
            return null;
        }
    }

    // The pull stops the moment the ceiling is passed — leaving the loop disposes the enumerator,
    // which stops a wire backend requesting further chunks — so an oversized file on a mount that
    // could not be statted costs one ceiling's worth of transfer, never the whole file. Null bytes
    // mean the cap was hit, and TotalBytes is then a floor rather than the size.
    public static async Task<FsResult<CappedBytes>> ReadCappedAsync(
        FileSystemResolution resolution, long ceiling, string asWhat, CancellationToken ct)
    {
        var held = new MemoryStream();
        long total = 0;

        try
        {
            await foreach (var chunk in resolution.Backend
                               .ReadChunksAsync(resolution.RelativePath, ct)
                               .WithCancellation(ct))
            {
                total += chunk.Length;
                if (total > ceiling)
                {
                    return new FsResult<CappedBytes>.Ok(new CappedBytes(null, total));
                }

                held.Write(chunk.Span);
            }
        }
        catch (NotSupportedException ex)
        {
            // The mounts with no bytes behind them (timers, schedules) render JSON and markdown. A
            // path spelled with an image's or a PDF's extension still reaches them, and the honest answer
            // is that this mount cannot serve bytes — not a picture decoded from a rendered document.
            return FsError.Fail<CappedBytes>(
                ToolError.Codes.UnsupportedOperation,
                $"{resolution.RelativePath} cannot be read as {asWhat}: {ex.Message}");
        }
        catch (FileSystemOperationException ex)
        {
            // The wire backend has no NotSupportedException to throw: every refusal a server
            // answers — a missing file, a jailed path, a mount with no bytes behind it — arrives as
            // this exception carrying the backend's own envelope. That envelope reaches the model,
            // as it does for a transfer, rather than escaping as a generic function failure.
            return new FsResult<CappedBytes>.Err(ex.Error);
        }

        return new FsResult<CappedBytes>.Ok(new CappedBytes(held.ToArray(), total));
    }

    public sealed record CappedBytes(byte[]? Bytes, long TotalBytes);
}
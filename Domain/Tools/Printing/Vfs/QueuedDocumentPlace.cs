using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;

namespace Domain.Tools.Printing.Vfs;

// A document's place in the queue. It is there, to be listed and printed, once all of it has come.
internal sealed class QueuedDocumentPlace(
    IPrintSpool spool, IPrinterClient printer, PrintQueueGate gate, string supportedFormats, string fileName) : IArrivalPlace
{
    // What a printer is told of any bytes: some reject a type they do not know.
    private const string ContentType = "application/octet-stream";

    public string Key => fileName;

    public static ToolErrorResult AlreadyQueued(string fileName) => ToolError.Result(
        ToolError.Codes.AlreadyExists, $"A job named '{fileName}' is already queued. Pass overwrite=true to replace it.");

    public async Task<ToolErrorResult?> RefusalAsync(BlobPart part, ReadOnlyMemory<byte> bytes, CancellationToken ct) =>
        CannotPrint(part, bytes.Span) ?? await AlreadyQueuedAsync(part, ct);

    // The first part carries the file header; reject formats the printer cannot render before
    // anything is spooled, so unsupported files fail the copy instead of printing as gibberish.
    private ToolErrorResult? CannotPrint(BlobPart part, ReadOnlySpan<byte> bytes) =>
        part.Offset == 0 && PrintableContent.DetectFormat(bytes) is var format && !PrintableContent.IsSupported(format, supportedFormats)
            ? ToolError.Result(ToolError.Codes.UnsupportedOperation,
                $"'{fileName}' looks like '{format}', which this printer cannot render. Supported formats: {supportedFormats}.",
                "Convert it to a supported format first (e.g. export an image as JPEG).")
            : null;

    private async Task<ToolErrorResult?> AlreadyQueuedAsync(BlobPart part, CancellationToken ct) =>
        !part.Overwrite && await spool.GetAsync(fileName, ct) is not null ? AlreadyQueued(fileName) : null;

    public async Task<ToolErrorResult?> PlaceAsync(BlobPart part, string file, CancellationToken ct)
    {
        using var _ = await gate.AcquireAsync(ct);
        if (await AlreadyQueuedAsync(part, ct) is { } queued)
        {
            return queued;
        }

        await spool.PutAsync(fileName, ContentType, file, CancelIfSubmittedAsync, ct);
        return null;
    }

    public async Task<FsResult<FsBlobWriteResult>> WriteAsync(BlobPart part, byte[] bytes, CancellationToken ct)
    {
        if (CannotPrint(part, bytes) is { } unprintable)
        {
            return new FsResult<FsBlobWriteResult>.Err(unprintable);
        }

        using var _ = await gate.AcquireAsync(ct);
        var queued = await spool.GetAsync(fileName, ct);
        if (part.Offset == 0 && !part.Overwrite && queued is not null)
        {
            return new FsResult<FsBlobWriteResult>.Err(AlreadyQueued(fileName));
        }

        // The queue is free between two parts of one document, so it may have been removed, or printed and
        // gone, or replaced: a part written where nothing leads up to it would print.
        if (part.Offset != 0 && queued?.SizeBytes != part.Offset)
        {
            return FsError.Invalid<FsBlobWriteResult>(
                $"offset {part.Offset} does not continue '{fileName}' ({(queued is null ? "no longer queued" : $"{queued.SizeBytes} bytes queued")}): "
                + "copy the document in again from its start.");
        }

        // A later chunk too: writes that went quiet past the debounce had their first part submitted, and
        // the document is printed whole or not at all.
        await CancelIfSubmittedAsync();
        await spool.WriteBytesAsync(fileName, ContentType, bytes, part.Offset, CancellationToken.None);
        return new FsResult<FsBlobWriteResult>.Ok(new FsBlobWriteResult
        {
            Path = part.Path,
            BytesWritten = bytes.Length,
            TotalBytes = part.Offset + bytes.Length
        });
    }

    // Takes no token, and what follows it is given none: a job the printer has cancelled is not printed any more, so what
    // it was cancelled for is seen to its end.
    public async Task CancelIfSubmittedAsync()
    {
        if (await spool.GetAsync(fileName, CancellationToken.None) is { IsSubmitted: true } entry)
        {
            await printer.CancelAsync(entry.JobId!.Value, CancellationToken.None);
        }
    }
}
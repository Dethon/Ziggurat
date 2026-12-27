using Domain.DTOs.Printing;

namespace Domain.Contracts;

// Disk-backed buffer for queued documents; metadata is tracked per filename.
public interface IPrintSpool
{
    // Any write leaves the document unsubmitted: what the printer was given is no longer what it holds.
    Task WriteBytesAsync(string fileName, string contentType, ReadOnlyMemory<byte> bytes, long offset, CancellationToken ct);

    // The same of a whole document that is a file on disk already, which is the spool's from here on. `ready` runs once
    // nothing is left that can be cancelled or run out of room, and the document takes its place when it has.
    Task PutAsync(string fileName, string contentType, string file, Func<Task> ready, CancellationToken ct);

    Task<(byte[] Bytes, bool Eof, long TotalBytes)> ReadBytesAsync(string fileName, long offset, int length, CancellationToken ct);

    Task<byte[]?> ReadAllBytesAsync(string fileName, CancellationToken ct);

    Task<SpoolEntry?> GetAsync(string fileName, CancellationToken ct);

    Task<IReadOnlyList<SpoolEntry>> ListAsync(CancellationToken ct);

    Task MarkSubmittedAsync(string fileName, int jobId, DateTimeOffset submittedAt, CancellationToken ct);

    Task SetMissingSinceAsync(string fileName, DateTimeOffset? missingSince, CancellationToken ct);

    Task RemoveAsync(string fileName, CancellationToken ct);
}
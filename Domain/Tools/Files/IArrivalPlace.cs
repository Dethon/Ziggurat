using Domain.DTOs.FileSystem;

namespace Domain.Tools.Files;

// Where one file goes once all of it has come (ArrivingFiles): all that differs from mount to mount.
public interface IArrivalPlace
{
    // The place itself and no other's: the parts kept for it are found again by this.
    string Key { get; }

    // Why the file cannot take this place with as much of it as has come, asked of every part before it is kept; null
    // where it can.
    Task<ToolErrorResult?> RefusalAsync(BlobPart part, ReadOnlyMemory<byte> bytes, CancellationToken ct);

    // Puts the whole file, kept at `file`, in its place in one step, or leaves what is there as it was. The kept file is
    // the place's to take.
    Task<ToolErrorResult?> PlaceAsync(BlobPart part, string file, CancellationToken ct);

    // A part from an agent that never says which is the last, written where it belongs as it comes.
    Task<FsResult<FsBlobWriteResult>> WriteAsync(BlobPart part, byte[] bytes, CancellationToken ct);
}
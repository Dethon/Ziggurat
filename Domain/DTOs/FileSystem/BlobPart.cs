namespace Domain.DTOs.FileSystem;

// One part of a file's bytes on its way to a mount, as fs_blob_write carries it.
public sealed record BlobPart(
    string Path, string ContentBase64, long Offset = 0, bool Overwrite = false, bool CreateDirectories = true);
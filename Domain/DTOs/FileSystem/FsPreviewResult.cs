namespace Domain.DTOs.FileSystem;

// What a mount answers of a call its person is about to be asked about. An error is why the call cannot be made at all, and
// nobody is asked about it.
public sealed record FsPreviewResult
{
    public required string Path { get; init; }

    // False for a call that does nothing worth a question, as `./send --help`: it is decided as any other then.
    public required bool Asks { get; init; }

    // Null where the mount has nothing to say of it, and the call is shown as the model wrote it.
    public CallPreview? Shows { get; init; }

    // Tells what is shown from anything else. It comes back with the call once the person said yes
    // (FileSystemCaller.Agreed), and a mount refuses the call where it would do another thing by then, or came without one.
    public string? Agrees { get; init; }

    // Said in one place because two say it: the backend base's default, and the proxy's answer for a mount that advertised
    // no preview.
    public static FsResult<FsPreviewResult> AsWritten(string path) =>
        new FsResult<FsPreviewResult>.Ok(new FsPreviewResult { Path = path, Asks = true });

    public static FsResult<FsPreviewResult> NothingToAsk(string path) =>
        new FsResult<FsPreviewResult>.Ok(new FsPreviewResult { Path = path, Asks = false });
}
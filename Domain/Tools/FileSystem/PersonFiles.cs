namespace Domain.Tools.FileSystem;

// Whether the channel a call's turn delivers to can put a file in front of its person, asked before
// file_show pulls a byte: the approval client puts it on each call's own arguments, as it does the
// turn's permissions, so a turn on a channel that shows none (voice) is told so rather than told the
// file was shown. A call with no approval client behind it carries none and is refused nothing here.
public sealed class PersonFiles(Func<CancellationToken, Task<bool>> taken)
{
    public static readonly object ContextKey = typeof(PersonFiles);

    public Task<bool> TakenAsync(CancellationToken ct) => taken(ct);
}
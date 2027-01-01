using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Files;

namespace Domain.Tools.FileSystem;

// A move of what matches in a directory, each thing into another directory under its own name. A mount with a table to
// move by (FileSystemMount.MoveTable) makes it one change of its own. Any other lists and moves, so what matches is listed
// and moved one after another, by the same transfer one path alone is moved by: on one mount or between two, with the
// refusals each would meet by itself. A condition is the table's alone, and refused wherever none would answer it.
internal static class MatchingMove
{
    // What did not go is told by name, up to these: a mount that refuses one usually refuses all, for one reason.
    private const int MostNamed = 20;

    // `into`: its source is the directory looked in, its destination the one they go into.
    public static async Task<FsResult<FsTransferResult>> RunAsync(
        TransferRequest into, MoveSelection which, IReadOnlyList<FileSystemMount> mounts, CancellationToken ct)
    {
        if (which.Patterns.Any(string.IsNullOrWhiteSpace))
        {
            return FsError.Invalid<FsTransferResult>("A pattern is blank, so nothing was moved.");
        }

        var table = ExecReach.MountAt(mounts, into.Source.MountPoint)?.MoveTable;
        var staysThere = ReferenceEquals(into.Source.Backend, into.Destination.Backend);
        return which.Where is not null && (table is null || !staysThere) ? Unanswered(into, table, mounts)
            : table is not null && staysThere ? await ByItsMountAsync(into, which, ct)
            : await OneByOneAsync(into, which.Patterns, ct);
    }

    private static FsResult<FsTransferResult> Unanswered(TransferRequest into, string? table, IReadOnlyList<FileSystemMount> mounts) =>
        table is not null
            ? FsError.Fail<FsTransferResult>(ToolError.Codes.UnsupportedOperation,
                $"`where` moves things within {into.Source.MountPoint} alone, so nothing was moved.",
                "To take them to another filesystem, name them with `patterns`.")
            : FsError.Fail<FsTransferResult>(ToolError.Codes.UnsupportedOperation,
                $"{into.Source.MountPoint} has no table for `where` to ask, so nothing was moved.",
                "Choose by name there, with `patterns`."
                + (VfsMoveTool.Tables(mounts) is { Length: > 0 } tables ? $" `where` works on {tables}." : ""));

    private static async Task<FsResult<FsTransferResult>> ByItsMountAsync(TransferRequest into, MoveSelection which, CancellationToken ct) =>
        (await into.Source.Backend.MoveMatchingAsync(
            into.Source.RelativePath, into.Destination.RelativePath, which, into.CreateDirectories, ct))
        .Map(moved => Told(into, moved.Moved, moved.Failed, bytes: 0, left: null, moved.Note));

    private static async Task<FsResult<FsTransferResult>> OneByOneAsync(
        TransferRequest into, IReadOnlyList<string> patterns, CancellationToken ct)
    {
        if (!(await into.Destination.Backend.InfoAsync(into.Destination.RelativePath, ct)).TryGetValue(out var there, out var unknown))
        {
            return new FsResult<FsTransferResult>.Err(unknown);
        }

        if (there is { Exists: true, IsDirectory: false })
        {
            return new FsResult<FsTransferResult>.Err(DiskTransfer.OfAnotherKind(into.DestinationPath, isDirectory: false));
        }

        if (!there.Exists && !into.CreateDirectories)
        {
            return FsError.Fail<FsTransferResult>(ToolError.Codes.NotFound, $"There is no directory {into.DestinationPath} to move them into.",
                "With createDirectories it is made.");
        }

        var listings = new List<FsGlobResult>();
        foreach (var pattern in patterns)
        {
            if (!(await into.Source.Backend.GlobAsync(into.Source.RelativePath, pattern, ct)).TryGetValue(out var listing, out var unlisted))
            {
                return new FsResult<FsTransferResult>.Err(unlisted);
            }

            listings.Add(listing);
        }

        var found = Found(into, listings);
        if (found.Count == 0)
        {
            return FsError.Fail<FsTransferResult>(ToolError.Codes.NotFound,
                $"Nothing in {into.SourcePath} that could be moved matches {string.Join(" or ", patterns)}.");
        }

        var moved = new List<FsTransferResult>();
        var left = new List<FsTransferEntry>();
        foreach (var path in found)
        {
            ct.ThrowIfCancellationRequested();
            var one = One(into, path);
            if ((await Transfer.RunAsync(one, ct)).TryGetValue(out var done, out var refused) && done.Status == FsTransferResult.Ok)
            {
                moved.Add(done);
            }
            else
            {
                left.Add(new FsTransferEntry
                {
                    Status = done?.Status ?? FsTransferResult.Failed,
                    Source = one.SourcePath,
                    Destination = one.DestinationPath,
                    Error = refused?.Message ?? done?.Note
                });
            }
        }

        return new FsResult<FsTransferResult>.Ok(Told(
            into, moved.Count, left.Count, moved.Sum(one => one.Bytes ?? one.Summary?.TotalBytes ?? 0),
            left.Count == 0 ? null : [.. left.Take(MostNamed)], Said(listings, left.Count)));
    }

    private static FsTransferResult Told(
        TransferRequest into, int moved, int failed, long bytes, IReadOnlyList<FsTransferEntry>? left, string? note) => new()
        {
            Status = failed == 0 ? FsTransferResult.Ok : moved == 0 ? FsTransferResult.Failed : FsTransferResult.Partial,
            Source = into.SourcePath,
            Destination = into.DestinationPath,
            Summary = new FsTransferSummary { Transferred = moved, Failed = failed, Skipped = 0, TotalBytes = bytes },
            Entries = left,
            Note = note
        };

    // What is moved, by its path on its mount: not what goes with a directory that is moved itself, nor the directory they
    // go into, one it is in, or what is in it already.
    private static IReadOnlyList<string> Found(TransferRequest into, IEnumerable<FsGlobResult> listings)
    {
        var goingTo = ReferenceEquals(into.Source.Backend, into.Destination.Backend) ? Segments(into.Destination.RelativePath) : null;
        var matched = listings
            .SelectMany(listing => listing.Entries.Except(listing.Rendered ?? [], StringComparer.Ordinal))
            .Select(entry => Transfer.ExtractTail(entry, into.Source.RelativePath)?.TrimEnd('/'))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(tail => $"{into.Source.RelativePath.TrimEnd('/')}/{tail}")
            .Where(path => goingTo is null || !IsWithin(goingTo, Segments(path)) && !Segments(path)[..^1].SequenceEqual(goingTo))
            .ToList();
        var taken = matched.Select(path => string.Join('/', Segments(path))).ToHashSet(StringComparer.Ordinal);
        return [.. matched.Where(path => !Above(Segments(path)).Any(taken.Contains))];
    }

    private static IEnumerable<string> Above(string[] segments) =>
        Enumerable.Range(1, segments.Length - 1).Select(depth => string.Join('/', segments[..depth]));

    private static bool IsWithin(string[] path, string[] directory) =>
        path.Length >= directory.Length && path[..directory.Length].SequenceEqual(directory);

    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static TransferRequest One(TransferRequest into, string path)
    {
        var lands = $"{into.Destination.RelativePath.TrimEnd('/')}/{Segments(path)[^1]}";
        return into with
        {
            Source = into.Source with { RelativePath = path },
            Destination = into.Destination with { RelativePath = lands },
            SourcePath = into.Source.ToVirtualPath(path),
            DestinationPath = into.Destination.ToVirtualPath(lands),
            // Whether there is a directory to go into was settled for all of them.
            CreateDirectories = true
        };
    }

    private static string? Said(IReadOnlyList<FsGlobResult> listings, int left)
    {
        var said = listings.Select(listing => listing.Note)
            .Append(listings.Any(listing => listing.Truncated || listing.BudgetReached)
                ? "More may match than one call moves: make the same call again for the rest."
                : null)
            .Append(left > MostNamed ? $"The first {MostNamed} that did not go are named." : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return said.Count == 0 ? null : string.Join(' ', said);
    }
}
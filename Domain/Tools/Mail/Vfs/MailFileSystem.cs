using System.Globalization;
using System.Text;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.DTOs.Tables;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;

namespace Domain.Tools.Mail.Vfs;

// The mailboxes of the person whose turn a call serves, as files. Everything listed or queried is the index's: nothing
// here asks a provider, and a listing holds the newest of a folder and says how many it leaves out.
//
// The server's one instance has no caller; the registrar asks for a view per call (For). A call naming nobody, and a person
// with no mailbox linked, are refused: an empty answer would read as an empty mailbox.
public sealed class MailFileSystem(
    IMailIndex index, IMailUpkeep upkeep, TimeZoneInfo serverZone, ITableEngine engine, IReadSnapshots snapshots)
    : FileSystemBackendBase
{
    public const string Name = "mail";

    private const string ReadmeName = "README.md";
    private const string TableName = "messages.parquet";
    private const string FoldersName = "folders";

    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private Account? _reader;
    private ICallHousehold? _household;

    // Asked once a call, which is one reading of the mailboxes however often it comes back to them.
    private Task<FsResult<Linked>>? _linked;

    public override FileSystemBackendBase For(FileSystemCaller caller)
    {
        var view = (MailFileSystem)MemberwiseClone();
        view._reader = Principal.Of(caller.Conversation)?.Account;
        view._household = caller.Household;
        view._linked = null;
        return view;
    }

    public override string FilesystemName => Name;

    public override bool IsPersonal => true;

    public override string DescribeMount =>
        "The mailboxes this turn's person linked, one directory each (/mail/outlook). Under <mailbox>/folders/ are its "
        + "folders and in them one directory per message, `<date> <who> - <subject> ~<key>`, found by its key alone. "
        + "Ask about more than a few messages with query, never by listing: tables messages (who, when, subject, folder, marks, "
        + "path) and folders, over every mailbox at once. README.md explains every column. <mailbox>/messages.parquet is "
        + "the same table for a script. Nobody else's mail is here.";

    public override string DescribeRead =>
        "Read README.md, which explains the tables, their columns and the paths. messages.parquet is a table and is not "
        + "read as text: ask it with query.";

    public override string DescribeInfo => "Get info about a path of the mailboxes: exists, isDirectory, size, lastModified.";

    public override string DescribeGlob =>
        "List mail folders, and the messages in one, matching a glob under basePath. Messages come newest first, at most "
        + $"{GlobFilesTool.FileResultCap}, with how many there are; a name starts with its date, so `2026-12-3*` narrows by day. "
        + "`*` matches one path segment, `**` recurses and stops at the messages, `?` one char, `{a,b}` brace alternation. A "
        + "trailing slash (e.g. `*/`) lists directories only.";

    public override string DescribeQuery =>
        "Answer one DuckDB SQL statement over every mailbox the person linked: tables messages (one row per message, with "
        + "its key, path, folder, received, sender, subject and marks) and folders, with the columns README.md explains. "
        + "`received` has a `received_local` sibling on the home's clock.";

    public override string DescribeBlobRead =>
        "Read a chunk of a file of the mailboxes as raw bytes (base64): a mailbox's messages.parquet, or the README.";

    private const string ForNobody =
        "This turn acts for nobody signed in, so it can read nobody's mail: /mail answers only for the person whose turn it "
        + "is, and a guest or a turn with no person behind it has none.";

    private const string NoneLinked = "This turn's person has linked no mailbox, so there is no mail of theirs to read here.";

    private const string WhereToLink =
        "They link one themselves, under Mailboxes on their account page, which their picture in the chat opens. Nobody can "
        + "do it for them.";

    public override async Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        (await ResolveAsync(path, ct)).TryGetValue(out var node, out var refused)
            ? node switch
            {
                MailNode.Readme => NumberedRead.Paged(path, MailReadme.For(await ZoneAsync(ct)), offset, limit),
                MailNode.MessagesTable => FsError.QueryOnly<FsReadResult>(FileSystemResolution.ToVirtualPath(MountPoint, path), MountPoint),
                _ => Invalid<FsReadResult>($"'{path}' is a directory; glob it to see what it holds.")
            }
            : new FsResult<FsReadResult>.Err(refused);

    public override async Task<FsResult<FsBlobReadResult>> ReadBlobAsync(string path, long offset, int length, CancellationToken ct)
    {
        if (!(await ResolveAsync(path, ct)).TryGetValue(out var node, out var refused))
        {
            return new FsResult<FsBlobReadResult>.Err(refused);
        }

        switch (node)
        {
            case MailNode.Readme:
                return RangeOf(await ReadmeAsync(ct), offset, length);
            case MailNode.MessagesTable table:
                var zone = await ZoneAsync(ct);
                var held = await snapshots.TakeAsync(
                    KeyOf(table.Of, zone), Math.Max(offset, 0), Math.Max(length, 0), c => ParquetAsync(table.Of, zone, c), ct);
                return held.Lost
                    ? Fail<FsBlobReadResult>(ToolError.Codes.TransientDependency,
                        $"'{path}' was rendered again since this read began, so its next bytes would be from another "
                        + "version of the file: read it again from the start.")
                    : RangeOf(held.Bytes ?? [], offset, length);
            default:
                return Invalid<FsBlobReadResult>($"'{path}' is a directory.");
        }
    }

    public override async Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct)
    {
        if (!(await ResolveAsync(path, ct)).TryGetValue(out var node, out var refused))
        {
            // One that is somewhere else is said so; a path nothing was ever at only does not exist.
            return refused is { ErrorCode: ToolError.Codes.NotFound, Hint: null }
                ? new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = false, Path = path })
                : new FsResult<FsInfoResult>.Err(refused);
        }

        return new FsResult<FsInfoResult>.Ok(new FsInfoResult
        {
            Exists = true,
            Path = path,
            IsDirectory = node.IsDirectory,
            Size = node switch
            {
                MailNode.Readme => (await ReadmeAsync(ct)).Length,
                MailNode.MessagesTable table => await SizeAsync(table.Of, ct),
                _ => null
            },
            LastModified = (node as MailNode.Message)?.It.ReceivedAt.UtcDateTime.ToString("O")
        });
    }

    public override async Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct)
    {
        if (!GlobPrologue(basePath, pattern).TryGetValue(out var scope, out var invalidPattern))
        {
            return new FsResult<FsGlobResult>.Err(invalidPattern);
        }

        if (!(await ResolveAsync(basePath, ct)).TryGetValue(out _, out var refused))
        {
            return new FsResult<FsGlobResult>.Err(refused);
        }

        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<FsGlobResult>.Err(none);
        }

        var (dirsOnly, matches) = scope;
        var inside = GlobReach.Of(basePath, pattern);
        var zone = await ZoneAsync(ct);
        var trees = await Task.WhenAll(linked.Mailboxes.Select(async mailbox => (Mailbox: mailbox, Tree: await TreeAsync(mailbox, ct))));
        var messages = (await Task.WhenAll(trees.Select(async at => await MessagesInAsync(at.Mailbox,
                [.. at.Tree.Folders.Where(place => inside($"{at.Mailbox.Directory}/{FoldersName}/{place.Path}"))], ct))))
            .SelectMany(found => found)
            .OrderByDescending(found => found.It.ReceivedAt);

        return GlobRegex.Guarded(pattern, () =>
        {
            var fixedEntries = trees
                .SelectMany(at => at.Tree.Folders
                    .Select(place => (Path: $"{at.Mailbox.Directory}/{FoldersName}/{place.Path}", IsDirectory: true))
                    .Prepend((Path: $"{at.Mailbox.Directory}/{FoldersName}", IsDirectory: true))
                    .Prepend((Path: $"{at.Mailbox.Directory}/{TableName}", IsDirectory: false))
                    .Prepend((Path: at.Mailbox.Directory, IsDirectory: true)))
                .Prepend((Path: ReadmeName, IsDirectory: false))
                .Where(entry => (!dirsOnly || entry.IsDirectory) && matches(entry.Path))
                .Select(entry => entry.IsDirectory ? $"/{entry.Path}/" : $"/{entry.Path}")
                .ToList();
            var found = messages
                .Select(message => PathOf(message.Of, message.Place, message.It, zone))
                .Where(matches)
                .Select(path => $"/{path}/")
                .ToList();
            var total = fixedEntries.Count + found.Count;
            var left = total - GlobFilesTool.FileResultCap;
            return new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = [.. fixedEntries.Concat(found).Take(GlobFilesTool.FileResultCap)],
                Truncated = left > 0,
                Total = total,
                Note = Joined(
                    left > 0 && found.Count > 0
                        ? $"{found.Count} messages match and the newest are here. Ask about the rest with query on {MountPoint}, "
                          + "or narrow the listing by date: a name starts with its own, as 2026-12-3*."
                        : null,
                    Standing(trees, linked.Troubles, zone))
            });
        });
    }

    // Whichever path under /mail it was asked at, a statement sees every mailbox of the person's: a folder is a column.
    public override async Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct)
    {
        if (!(await ResolveAsync(path, ct)).TryGetValue(out _, out var refused))
        {
            return new FsResult<FsQueryResult>.Err(refused);
        }

        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<FsQueryResult>.Err(none);
        }

        var zone = await ZoneAsync(ct);
        var contents = await Task.WhenAll(linked.Mailboxes.Select(mailbox => ContentsAsync(mailbox, ct)));
        var answered = await engine.QueryAsync(
            [MailTables.Messages(contents, MountPoint, zone), MailTables.Folders(contents, MountPoint)], zone, sql, maxRows, ct);
        return answered.TryGetValue(out var answer, out var error)
            ? new FsResult<FsQueryResult>.Ok(answer with
            {
                Path = path,
                Note = Standing([.. contents.Select(c => (c.Mailbox, c.Tree))], linked.Troubles, zone)
            })
            : new FsResult<FsQueryResult>.Err(error.ErrorCode == ToolError.Codes.InvalidArgument
                ? error with { Hint = $"{MountPoint}/{ReadmeName} explains every table and column." }
                : error);
    }

    private async Task<FsResult<MailNode>> ResolveAsync(string? path, CancellationToken ct)
    {
        if (_reader is null)
        {
            return Fail<MailNode>(ToolError.Codes.PermissionDenied, ForNobody);
        }

        var segments = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments is [ReadmeName])
        {
            return Found(new MailNode.Readme());
        }

        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<MailNode>.Err(none);
        }

        if (segments.Length == 0)
        {
            return Found(new MailNode.Root());
        }

        return linked.Mailboxes.FirstOrDefault(m => m.Directory.Equals(segments[0], StringComparison.OrdinalIgnoreCase)) is not { } mailbox
            ? NotFound<MailNode>(path!)
            : segments[1..] switch
            {
                [] => Found(new MailNode.Mailbox(mailbox)),
                [TableName] => Found(new MailNode.MessagesTable(mailbox)),
                [FoldersName] => Found(new MailNode.Folders(mailbox)),
                [FoldersName, .. var under] => await InFoldersAsync(mailbox, path!, under, ct),
                _ => NotFound<MailNode>(path!)
            };
    }

    private async Task<FsResult<MailNode>> InFoldersAsync(
        IndexedMailbox mailbox, string path, string[] segments, CancellationToken ct)
    {
        var tree = await TreeAsync(mailbox, ct);
        var (place, named) = tree.Locate(segments);
        if (segments.Length == named)
        {
            return Found(new MailNode.Folder(mailbox, place!));
        }

        if (segments.Length != named + 1 || MailNames.NumberIn(segments[^1]) is not { } number)
        {
            return NotFound<MailNode>(path);
        }

        var message = await index.MessageAsync(_reader!, mailbox.Id, number, ct);
        return message switch
        {
            null => NotFound<MailNode>(path),
            { FolderId: { } folder } when place is not null && folder == place.Folder.Id =>
                Found(new MailNode.Message(mailbox, place, message)),
            { FolderId: { } folder } when tree.Folders.FirstOrDefault(p => p.Folder.Id == folder) is { } elsewhere =>
                Fail<MailNode>(ToolError.Codes.NotFound, $"Path not found: {path}",
                    $"{MailNames.KeyOf(number)} is now at {MountPoint}/{PathOf(mailbox, elsewhere, message, await ZoneAsync(ct))}."),
            _ => Fail<MailNode>(ToolError.Codes.NotFound, $"Path not found: {path}",
                $"{MailNames.KeyOf(number)} is no longer in the mailbox.")
        };
    }

    // The person's mailboxes as they are now, or why there are none to answer from.
    private Task<FsResult<Linked>> LinkedAsync(CancellationToken ct) => _linked ??= AskLinkedAsync(ct);

    private async Task<FsResult<Linked>> AskLinkedAsync(CancellationToken ct)
    {
        if (_reader is not { } reader)
        {
            return Fail<Linked>(ToolError.Codes.PermissionDenied, ForNobody);
        }

        var troubles = await upkeep.FreshenAsync(reader, ct);
        var mailboxes = await index.MailboxesAsync(reader, ct);
        return mailboxes.Count > 0
            ? new FsResult<Linked>.Ok(new Linked(mailboxes, troubles))
            : Fail<Linked>(ToolError.Codes.Authentication, NoneLinked, WhereToLink);
    }

    private async Task<MailTree> TreeAsync(IndexedMailbox mailbox, CancellationToken ct) =>
        new(await index.FoldersAsync(_reader!, mailbox.Id, ct));

    private async Task<MailboxContents> ContentsAsync(IndexedMailbox mailbox, CancellationToken ct)
    {
        var tree = await TreeAsync(mailbox, ct);
        return new MailboxContents(mailbox, tree, await index.MessagesAsync(
            _reader!, mailbox.Id, [.. tree.Folders.Select(place => place.Folder.Id)], ct));
    }

    private async Task<IReadOnlyList<(IndexedMailbox Of, MailPlace Place, IndexedMessage It)>> MessagesInAsync(
        IndexedMailbox mailbox, IReadOnlyList<MailPlace> places, CancellationToken ct)
    {
        if (places.Count == 0)
        {
            return [];
        }

        var byFolder = places.ToDictionary(place => place.Folder.Id);
        return [.. (await index.MessagesAsync(_reader!, mailbox.Id, byFolder.Keys, ct))
            .Select(message => (mailbox, byFolder[message.FolderId!.Value], message))];
    }

    private static string PathOf(IndexedMailbox mailbox, MailPlace place, IndexedMessage message, TimeZoneInfo zone) =>
        $"{mailbox.Directory}/{FoldersName}/{place.Path}/{MailNames.MessageSegment(message, zone, place.HoldsOwn)}";

    // What an answer from the index leaves out: what it does not hold yet and how old it is, or null where it is the
    // mailboxes as they are.
    private string? Standing(
        IReadOnlyList<(IndexedMailbox Mailbox, MailTree Tree)> mailboxes, IReadOnlyDictionary<string, MailTrouble> troubles,
        TimeZoneInfo zone) =>
        Joined([.. mailboxes.Select(at => StandingOf(
            at.Mailbox, [.. at.Tree.Folders.Where(place => !place.Folder.IsCopied)],
            troubles.TryGetValue(at.Mailbox.Id, out var trouble) ? trouble : null, zone))]);

    private string? StandingOf(IndexedMailbox mailbox, IReadOnlyList<MailPlace> filling, MailTrouble? trouble, TimeZoneInfo zone)
    {
        var at = $"{MountPoint}/{mailbox.Directory}";
        var asItWas = (mailbox.RefreshedAt ?? mailbox.BegunAt) is { } known
            ? $"what is here is as it was at {Written(known, zone)}"
            : "nothing of it is here";
        return (mailbox, trouble) switch
        {
            ({ Ended: true }, _) =>
                $"The sign-in of {at} has ended, so {asItWas}: its person links it again under Mailboxes on their account page.",
            (_, MailTrouble.NoMailbox) =>
                $"The account linked as {at} has no mailbox of its own, so there is no mail of it to read: its person links another "
                + "under Mailboxes on their account page.",
            ({ BegunAt: null }, _) => $"{at} was linked lately and nothing of it is here yet: ask again in a while.",
            (_, MailTrouble.Behind) => Joined($"{at} could not be brought up to date just now, so {asItWas}.", Filling(at, filling, zone)),
            _ => Filling(at, filling, zone)
        };
    }

    private static string? Filling(string at, IReadOnlyList<MailPlace> filling, TimeZoneInfo zone) => filling switch
    {
        [] => null,
        _ when filling.Any(place => place.Folder.CopiedBackTo is null) =>
            $"{at} is still being copied for the first time, newest first: only its newest messages are here yet, and an answer "
            + "counts those alone.",
        // The minute after the oldest copied, since others may have come in the same one.
        _ => $"{at} is still being copied for the first time, newest first: every message since "
             + $"{Written(filling.Max(place => place.Folder.CopiedBackTo)!.Value.AddMinutes(1), zone)} is here, and older ones are "
             + "not all."
    };

    private static string Written(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string? Joined(params IReadOnlyList<string?> notes) =>
        notes.OfType<string>().ToList() is { Count: > 0 } said ? string.Join(' ', said) : null;

    private Task<TimeZoneInfo> ZoneAsync(CancellationToken ct) => _household.ZoneAsync(serverZone, ct);

    private async Task<byte[]> ReadmeAsync(CancellationToken ct) => _utf8.GetBytes(MailReadme.For(await ZoneAsync(ct)));

    private async Task<long?> SizeAsync(IndexedMailbox mailbox, CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        return (await snapshots.PeekAsync(KeyOf(mailbox, zone), c => ParquetAsync(mailbox, zone, c), ct)).Bytes?.LongLength;
    }

    private async Task<byte[]?> ParquetAsync(IndexedMailbox mailbox, TimeZoneInfo zone, CancellationToken ct) =>
        await engine.ParquetAsync(MailTables.Messages([await ContentsAsync(mailbox, ct)], MountPoint, zone), ct);

    private static string KeyOf(IndexedMailbox mailbox, TimeZoneInfo zone) => $"{mailbox.Id}@{zone.Id}";

    private static FsResult<MailNode> Found(MailNode node) => new FsResult<MailNode>.Ok(node);

    private sealed record Linked(IReadOnlyList<IndexedMailbox> Mailboxes, IReadOnlyDictionary<string, MailTrouble> Troubles);
}
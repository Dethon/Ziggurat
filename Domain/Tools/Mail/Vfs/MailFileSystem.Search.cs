using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Contacts;
using Domain.Tools.Mail.Drafting;
using Domain.Tools.Mail.Reading;
using Domain.Tools.Text;

namespace Domain.Tools.Mail.Vfs;

// Words found in mail: by whoever keeps it across messages, and line by line inside one.
public sealed partial class MailFileSystem
{
    public override async Task<FsResult<FsSearchResult>> SearchAsync(
        string query, bool regex, string? path, string? directoryPath, string? filePattern, int maxResults, int contextLines,
        VfsTextSearchOutputMode outputMode, CancellationToken ct)
    {
        var scan = new FsSearchScan
        {
            Query = query, Regex = regex, Path = path ?? directoryPath ?? "/", MaxResults = maxResults, ContextLines = contextLines,
            OutputMode = outputMode
        };
        if (!(await ResolveAsync(scan.Path, ct)).TryGetValue(out var node, out var refused))
        {
            return new FsResult<FsSearchResult>.Err(refused);
        }

        if (!CompileFilePattern(filePattern).TryGetValue(out var admits, out var invalidPattern))
        {
            return new FsResult<FsSearchResult>.Err(invalidPattern);
        }

        return node switch
        {
            MailNode.MessagesTable => FsError.QueryOnly<FsSearchResult>(FileSystemResolution.ToVirtualPath(MountPoint, scan.Path), MountPoint),
            MailNode.Readme => await SearchNodesAsync(
                [$"/{ReadmeName}"], async (readme, c) => (readme, MailReadme.For(await ZoneAsync(c), Actions)), scan, ct),
            MailNode.Message or MailNode.Attachments or MailNode.InAMessage => await SearchInAMessageAsync(node, scan, admits, ct),
            MailNode.Action action => ExecutableOnly<FsSearchResult>(scan.Path, action.Name),
            MailNode.Send => ExecutableOnly<FsSearchResult>(scan.Path, MailNode.Send.Name),
            MailNode.Operation operation => await SearchNodesAsync(
                [scan.Path], async (file, c) => (file, await OperationAsync(operation, c)), scan, ct),
            MailNode.Drafts at => await SearchNodesAsync(
                (await DraftsInAsync(at.Of, await TreeAsync(at.Of, ct), ct)).Select(draft => new MailNode.MessageFile(draft, DraftFile.Name)),
                async (file, c) => ($"/{DraftPathOf(file.Holding)}/{file.Name}", (await WrittenAsync(file, c)).TryGetValue(out var said, out _) ? TextFile.Of(said) : null),
                scan, ct),
            MailNode.Contact contact => await SearchNodesAsync(
                [scan.Path], (file, _) => ValueTask.FromResult((file, (string?)ContactFile.Write(contact.It.It))), scan, ct),
            MailNode.Contacts at => (await ContactsOfAsync(at.Of, anew: false, ct)).TryGetValue(out var here, out var unread)
                ? (await SearchNodesAsync(here.All, (contact, _) => ValueTask.FromResult(($"/{PathOf(at.Of, contact)}", (string?)ContactFile.Write(contact.It))), scan, ct))
                    .Map(found => found with { Note = here.Note })
                : new FsResult<FsSearchResult>.Err(unread),
            MailNode.Rule rule => await SearchNodesAsync([scan.Path], async (file, c) => (file, await RuleTextAsync(rule, c)), scan, ct),
            MailNode.Rules at => (await RulesOfAsync(at.Of, anew: false, ct)).TryGetValue(out var all, out var unasked)
                ? await SearchNodesAsync(all, async (rule, c) => ($"/{at.Of.Directory}/{RulesName}/{rule.Name}", await RuleTextAsync(rule, c)), scan, ct)
                : new FsResult<FsSearchResult>.Err(unasked),
            MailNode.Operations => Invalid<FsSearchResult>(
                $"What was done is not searched: list {scan.Path}, newest first, and read the one you need."),
            _ when regex => Fail<FsSearchResult>(ToolError.Codes.InvalidArgument,
                "Whoever keeps the mailbox searches it, by words: it takes no regex.",
                $"Search for the words themselves, or match a pattern over subject, sender and preview with query on {MountPoint}, as "
                + "regexp_matches(subject, '…')."),
            _ when !admits(MessageName) => Invalid<FsSearchResult>(
                $"A search of mail answers messages, each as its {MessageName}: leave filePattern out. What came attached is searched with them."),
            _ when MailSearch.WordsOf(query) is not { Count: > 0 } => Invalid<FsSearchResult>("There is no word in query to search for."),
            _ => await SearchMailAsync(node, scan, ct)
        };
    }

    // As its provider finds it: every message in reach that holds the words, whether or not a line of its own shows them.
    private async Task<FsResult<FsSearchResult>> SearchMailAsync(MailNode node, FsSearchScan scan, CancellationToken ct)
    {
        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<FsSearchResult>.Err(none);
        }

        var words = MailSearch.WordsOf(scan.Query);
        var zone = await ZoneAsync(ct);
        var asked = await Task.WhenAll(linked.Mailboxes
            .Where(mailbox => node is MailNode.Root || mailbox == OfMailbox(node))
            .Select(async mailbox =>
            {
                var tree = await TreeAsync(mailbox, ct);
                var found = await AskedAsync(mailbox, $"{MountPoint}/{mailbox.Directory} could not be searched just now.",
                    async Task<FsResult<FoundInMailbox>> () => new FsResult<FoundInMailbox>.Ok(await FoundInAsync(mailbox, tree, node, words, scan, ct)));
                return (Mailbox: mailbox, Tree: tree, Found: found);
            }));
        var answered = asked.Select(at => at.Found).OfType<FsResult<FoundInMailbox>.Ok>().Select(ok => ok.Value).ToList();
        var failed = asked.Select(at => at.Found).OfType<FsResult<FoundInMailbox>.Err>().Select(err => err.Error).ToList();
        if (answered.Count == 0)
        {
            return new FsResult<FsSearchResult>.Err(failed[0]);
        }

        var results = answered
            .SelectMany(found => found.Shown)
            .OrderByDescending(shown => shown.It.ReceivedAt)
            .Take(scan.MaxResults)
            .Select(shown => shown.Result)
            .ToList();
        var known = answered.Sum(found => found.Known);
        var elsewhere = answered.Sum(found => found.Total) - known;
        return new FsResult<FsSearchResult>.Ok(new FsSearchResult
        {
            Query = scan.Query,
            Regex = false,
            Path = scan.Path,
            FilesSearched = known,
            FilesWithMatches = known,
            TotalMatches = known,
            Truncated = known > results.Count || answered.Any(found => found.IsCut),
            Results = results,
            Note = MailStanding.Joined(
                [
                    .. failed.Select(error => error.Message),
                    answered.Any(found => found.IsCut)
                        ? "A search answers the newest few hundred messages and no more, so older ones that hold these words are not here: "
                          + "search one folder, or add a word."
                        : null,
                    elsewhere > 0 ? $"{elsewhere} more hold these words and are not copied here yet, so they have no path to give." : null,
                    MailStanding.Of(MountPoint, [.. asked.Select(at => (at.Mailbox, at.Tree))], linked.Troubles, zone)
                ])
        });
    }

    private async Task<FoundInMailbox> FoundInAsync(
        IndexedMailbox mailbox, MailTree tree, MailNode node, IReadOnlyList<string> words, FsSearchScan scan, CancellationToken ct)
    {
        IReadOnlyList<IndexedFolder> folders = node is MailNode.Folder { Place: var top }
            ? [.. tree.Folders.Where(place => place.Path == top.Path || place.Path.StartsWith($"{top.Path}/", StringComparison.Ordinal)).Select(place => place.Folder)]
            : [];
        var found = await reader.SearchAsync(_reader!, mailbox, words, folders, ct);
        var zone = await ZoneAsync(ct);
        var pathOf = PathsIn(mailbox, tree, zone);
        var known = found.Messages.Where(message => pathOf(message).Length > 0).ToList();
        var shown = known.Take(scan.MaxResults).ToList();
        var said = scan.OutputMode == VfsTextSearchOutputMode.FilesOnly
            ? []
            : (await reader.MessagesAsync(_reader!, mailbox, shown, ct)).ToDictionary(
                read => read.It.Number, read => MailSearch.LinesIn(MailPages.Message(read, pathOf, zone), words, scan.ContextLines));
        return new FoundInMailbox(
            [
                .. shown.Select(message => (message, new FsSearchFileResult
                {
                    File = $"{pathOf(message)[MountPoint.Length..]}/{MessageName}",
                    Matches = said.GetValueOrDefault(message.Number)
                }))
            ],
            known.Count, found.Total, found.IsCut);
    }

    private static IndexedMailbox? OfMailbox(MailNode node) => node switch
    {
        MailNode.Mailbox mailbox => mailbox.Of,
        MailNode.Action action => action.Of,
        MailNode.Folders folders => folders.Of,
        MailNode.Folder folder => folder.Of,
        _ => null
    };

    // Its text as it is read, line by line, and that of the files that came with it.
    private async Task<FsResult<FsSearchResult>> SearchInAMessageAsync(
        MailNode node, FsSearchScan scan, Func<string, bool> admits, CancellationToken ct)
    {
        if (!(await FilesOfAsync(node, ct)).TryGetValue(out var files, out var gone))
        {
            return new FsResult<FsSearchResult>.Err(gone);
        }

        var texts = new List<(string Path, string Text)>();
        var left = new List<string>();
        foreach (var file in files.Where(file => admits(file.Within.Split('/')[^1])))
        {
            if (file is MailNode.Attachment attachment && (Unservable(attachment) is not null || IsMedia(attachment.File.Name)))
            {
                left.Add(file.Within);
                continue;
            }

            if (!(await WrittenAsync(file, ct)).TryGetValue(out var written, out var failed))
            {
                return new FsResult<FsSearchResult>.Err(failed);
            }

            if (TextFile.Of(written) is { } text)
            {
                texts.Add((node is MailNode.InAMessage ? scan.Path : $"{DirectoryOf(node, scan.Path)}/{file.Within}", text));
            }
            else
            {
                left.Add(file.Within);
            }
        }

        return (await SearchNodesAsync(texts, (file, _) => ValueTask.FromResult((file.Path, (string?)file.Text)), scan, ct)).Map(found => found with
        {
            Note = left.Count == 0 ? null : $"Only text is searched here, so these were not: {string.Join(", ", left)}. A search of the folder it is in may find words in them."
        });
    }

    private async Task<FsResult<IReadOnlyList<MailNode.InAMessage>>> FilesOfAsync(MailNode node, CancellationToken ct)
    {
        if (node is MailNode.InAMessage only)
        {
            return new FsResult<IReadOnlyList<MailNode.InAMessage>>.Ok([only]);
        }

        var message = MessageOf(node)!;
        return (await AttachedAsync(message, ct)).TryGetValue(out var attached, out var failed)
            ? new FsResult<IReadOnlyList<MailNode.InAMessage>>.Ok(
            [
                .. node is MailNode.Message ? TextsOf(message).Select(name => new MailNode.MessageFile(message, name)) : [],
                .. attached.Select(file => new MailNode.Attachment(message, file))
            ])
            : new FsResult<IReadOnlyList<MailNode.InAMessage>>.Err(failed);
    }

    private static bool IsMedia(string name) =>
        (ImageFileKinds.MediaTypeFor(name) ?? VideoFileKinds.MediaTypeFor(name)
            ?? AudioFileKinds.MediaTypeFor(name) ?? DocumentFileKinds.MediaTypeFor(name)) is not null;

    // The message's own directory, as the path that led into it spells it.
    private static string DirectoryOf(MailNode node, string path) =>
        node is MailNode.Attachments ? path.TrimEnd('/')[..^(MailNode.Attachments.Name.Length + 1)] : path.TrimEnd('/');

    // Shown is what of it has room in the answer, Known what the index knows of the Total.
    private sealed record FoundInMailbox(
        IReadOnlyList<(IndexedMessage It, FsSearchFileResult Result)> Shown, int Known, int Total, bool IsCut);
}
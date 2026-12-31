using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.Files;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Drafting;
using Domain.Tools.Mail.Reading;
using Domain.Tools.Text;

namespace Domain.Tools.Mail.Vfs;

// The drafts begun here, each a directory that is written as files are: its draft.md, and the files that go with it. A draft
// begun in Outlook is a message of the mailbox's drafts folder like any other, which is read and not written.
public sealed partial class MailFileSystem
{
    private const string DraftsName = "drafts";
    private const int MostDraftName = 100;

    // More than anybody writes, and less than whoever keeps the mailbox takes in one go.
    private const int MostDraftBytes = 1024 * 1024;

    public override TextEditMatching EditMatching => TextEditMatching.First;

    public override string DescribeCreate =>
        "Write a draft: <mailbox>/drafts/<a name of yours>/draft.md, with to, cc, bcc and subject between two lines of `---` and a "
        + "Markdown text under them. reply_to: <a message's key> answers that message, and reply_to_all everybody it went to: "
        + "leave to, cc and subject out, and they are as Outlook has them. It is a draft in the person's own mailbox, where they "
        + "can finish it. Nothing is sent by writing it. A file goes with it by being copied into the draft's attachments/. Or a rule "
        + "Outlook runs on what arrives in the inbox: <mailbox>/rules/<a name for it>.json, with when, unless and do, as README.md "
        + "explains. The person is shown it and asked each time. Or a contact, <mailbox>/contacts/<their name>.json: name, emails, mobile and "
        + "the other parts README.md names.";

    public override string DescribeEdit =>
        "Change a draft written here: its draft.md. Or a contact, its contacts/<name>.json: what you leave as it is stays. Or a rule, its rules/<name>.json: to turn it off, reorder it, or have it do "
        + "otherwise; the person is asked each time. The rest of the mail is never written over, nor is a draft its person began or "
        + "changed in Outlook.";

    public override string DescribeCopy =>
        "Attach what came with a message, or one of its texts, to a draft: copy it into <mailbox>/drafts/<name>/attachments/.";

    public override async Task<FsResult<FsCreateResult>> CreateAsync(
        string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (IsUnderRules(path))
        {
            return (await ChangeRuleAsync(new AskedCall(FileSystemOperations.Create, path) { Content = content, Overwrite = overwrite }, ct))
                .Map(rule => new FsCreateResult
                {
                    Status = overwrite ? "overwritten" : "created", FilePath = path, Size = MailPages.SizeOf(_utf8.GetByteCount(content)),
                    Lines = content.Split('\n').Length, Note = rule.Note
                });
        }

        if (IsUnder(path, ContactsName))
        {
            return (await WriteContactAsync(path, content, overwrite, ct)).Map(note => new FsCreateResult
            {
                Status = overwrite ? "overwritten" : "created", FilePath = path, Size = MailPages.SizeOf(_utf8.GetByteCount(content)),
                Lines = content.Split('\n').Length, Note = note
            });
        }

        if (!(await SpotAsync(path, ct)).TryGetValue(out var spot, out var refused))
        {
            return new FsResult<FsCreateResult>.Err(refused);
        }

        return (spot.File is null
                ? await WriteDraftAsync(spot, content, overwrite, ct)
                : await AttachAsync(spot, _utf8.GetBytes(content), overwrite, ct))
            .Map(note => new FsCreateResult
            {
                Status = spot.IsThere ? "overwritten" : "created",
                FilePath = path,
                Size = MailPages.SizeOf(_utf8.GetByteCount(content)),
                Lines = content.Split('\n').Length,
                Note = note
            });
    }

    public override async Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct)
    {
        if (IsUnderRules(path))
        {
            return (await ChangeRuleAsync(new AskedCall(FileSystemOperations.Edit, path) { Edits = edits }, ct)).Map(rule => new FsEditResult
            {
                Status = "success", FilePath = path, TotalOccurrencesReplaced = rule.Applied.Sum(edit => edit.OccurrencesReplaced), Edits = rule.Applied, Note = rule.Note
            });
        }

        if (IsUnder(path, ContactsName))
        {
            return await EditContactAsync(path, edits, ct);
        }

        if (!(await SpotAsync(path, ct)).TryGetValue(out var spot, out var refused))
        {
            return new FsResult<FsEditResult>.Err(refused);
        }

        if (spot.File is not null)
        {
            return Fail<FsEditResult>(ToolError.Codes.UnsupportedOperation, $"'{path}' goes with the draft as it is, and is not edited there.",
                "Change the file where it came from, and copy it here again with overwrite.");
        }

        if (spot.Draft is not { Written: { } draft })
        {
            return NotFound<FsEditResult>(path);
        }

        if (spot.Of.Ended)
        {
            return SignInEnded<FsEditResult>(spot.Of);
        }

        return await AskedAsync(spot.Of, AwayFor(spot), async () =>
        {
            var read = await drafts.ReadAsync(_reader!, spot.Of, draft, ct);
            if (read is not { File: { } file, IsTheirs: false })
            {
                return new FsResult<FsEditResult>.Err(WhyNotWritten(spot, read.IsTheirs ? ChangeEnd.Changed : read.End));
            }

            if (!TextEdits.Apply(file.Write(), edits).TryGetValue(out var applied, out var unmatched))
            {
                return new FsResult<FsEditResult>.Err(unmatched);
            }

            if (!DraftFile.Parse(applied.Text).TryGetValue(out var what, out var wrong))
            {
                return new FsResult<FsEditResult>.Err(wrong);
            }

            return (await KeptAsync(spot, what, read, ct)).Map(note => new FsEditResult
            {
                Status = "success",
                FilePath = path,
                TotalOccurrencesReplaced = applied.Total,
                Edits = applied.Details,
                Note = note
            });
        });
    }

    public override async Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(BlobPart part, CancellationToken ct) =>
        IsUnderRules(part.Path) ? RuleStays<FsBlobWriteResult>(part.Path)
        : IsUnder(part.Path, ContactsName) ? await arriving.TakeAsync(part, new ContactPlace(this, part.Path), ct)
        : (await SpotAsync(part.Path, ct)).TryGetValue(out var spot, out var refused)
            ? await arriving.TakeAsync(part, new DraftPlace(this, spot), ct)
            : new FsResult<FsBlobWriteResult>.Err(refused);

    // Only within the mount, where nothing else is written: what comes from another mount comes as bytes.
    public override async Task<FsResult<FsCopyResult>> CopyAsync(
        string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (IsUnderRules(destinationPath))
        {
            return RuleStays<FsCopyResult>(destinationPath);
        }

        if (IsUnder(destinationPath, ContactsName))
        {
            return Invalid<FsCopyResult>($"A contact is written, not copied: create {destinationPath} with what it says.");
        }

        if (!(await ResolveAsync(sourcePath, ct)).TryGetValue(out var node, out var refused))
        {
            return new FsResult<FsCopyResult>.Err(refused);
        }

        if (node is not (MailNode.InAMessage or MailNode.Attachments))
        {
            return Fail<FsCopyResult>(ToolError.Codes.UnsupportedOperation,
                $"'{sourcePath}' is not copied within {MountPoint}: only the files of a message are, into a draft's {MailNode.Attachments.Name}/.",
                "Mail is moved from one folder to another, and copied whole to another mount.");
        }

        if (!(await FilesOfAsync(node, ct)).TryGetValue(out var files, out var gone))
        {
            return new FsResult<FsCopyResult>.Err(gone);
        }

        var into = destinationPath.TrimEnd('/');
        var isInto = node is MailNode.Attachments || into.EndsWith($"/{MailNode.Attachments.Name}", StringComparison.Ordinal);
        long bytes = 0;
        foreach (var file in files)
        {
            if (!(await SpotAsync(isInto ? $"{into}/{file.Within.Split('/')[^1]}" : into, ct)).TryGetValue(out var spot, out var nowhere))
            {
                return new FsResult<FsCopyResult>.Err(nowhere);
            }

            if (spot.File is null)
            {
                return Invalid<FsCopyResult>($"What a draft says is written, not copied: create {destinationPath} with its text.");
            }

            if (!(await WrittenAsync(file, ct)).TryGetValue(out var held, out var unread))
            {
                return new FsResult<FsCopyResult>.Err(unread);
            }

            if (!(await AttachAsync(spot, held, overwrite, ct)).TryGetValue(out _, out var failed))
            {
                return new FsResult<FsCopyResult>.Err(failed);
            }

            bytes += held.Length;
        }

        return new FsResult<FsCopyResult>.Ok(new FsCopyResult { Status = "copied", Source = sourcePath, Destination = destinationPath, Bytes = bytes });
    }

    // Those not thrown away, each by a name of its own: of two under one, as after an undo, the older is told by its key too.
    private async Task<IReadOnlyList<MailNode.Message>> DraftsInAsync(IndexedMailbox mailbox, MailTree tree, CancellationToken ct)
    {
        var places = tree.Folders.ToDictionary(place => place.Folder.Id);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. (await drafts.AllAsync(_reader!, mailbox.Id, ct))
                .Select(draft => (Draft: draft, Place: places.GetValueOrDefault(draft.It.FolderId ?? 0)))
                .Where(at => at.Place is not null && !at.Place.IsWithin(MailFolderRole.Deleted))
                .Select(at => new MailNode.Message(mailbox, at.Place!, at.Draft.It)
                {
                    Written = taken.Add(at.Draft.Name) ? at.Draft : at.Draft with { Name = $"{at.Draft.Name} {MailNames.KeyOf(at.Draft.It.Number)}" }
                })
        ];
    }

    private async Task<MailNode.Message?> DraftNamedAsync(IndexedMailbox mailbox, string name, CancellationToken ct) =>
        (await DraftsInAsync(mailbox, await TreeAsync(mailbox, ct), ct))
        .FirstOrDefault(draft => draft.Written!.Name.Equals(name.Normalize(), StringComparison.OrdinalIgnoreCase));

    private static string DraftPathOf(MailNode.Message draft) => $"{draft.Of.Directory}/{DraftsName}/{draft.Written!.Name}";

    private static IReadOnlyList<string> TextsOf(MailNode.Message message) => message.Written is null ? _messageFiles : [DraftFile.Name];

    // Those it holds by itself, whatever came with it.
    private static IReadOnlyList<string> FilesIn(MailNode.Message message) =>
        message.Written is null ? TextsOf(message) : [.. TextsOf(message), MailNode.Send.Name];

    // The place of a draft's file that a path to be written names, there yet or not.
    private async Task<FsResult<DraftSpot>> SpotAsync(string path, CancellationToken ct)
    {
        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<DraftSpot>.Err(none);
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (linked.Mailboxes.FirstOrDefault(m => segments is [var directory, ..] && m.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase))
            is not { } mailbox)
        {
            return Fail<DraftSpot>(ToolError.Codes.UnsupportedOperation, $"'{path}' is not written here.", HowToDraft(linked.Mailboxes[0]));
        }

        var file = segments[1..] is [DraftsName, _, MailNode.Attachments.Name, var attached] ? attached.Normalize() : null;
        if (segments[1..] is not ([DraftsName, _, DraftFile.Name] or [DraftsName, _, MailNode.Attachments.Name, _]))
        {
            return await NotADraftsAsync(mailbox, path, isUnderDrafts: segments is [_, DraftsName, ..], ct);
        }

        var name = segments[2].Normalize();
        if (await DraftNamedAsync(mailbox, name, ct) is { } draft)
        {
            return new FsResult<DraftSpot>.Ok(new DraftSpot(mailbox, name, draft, file));
        }

        return file is not null
            ? Fail<DraftSpot>(ToolError.Codes.NotFound, $"There is no draft '{name}' to put a file into.",
                $"Write {MountPoint}/{mailbox.Directory}/{DraftsName}/{name}/{DraftFile.Name} first.")
            : name.Length > MostDraftName || name != name.Trim() || MailNames.FolderSegment(name) != name
                ? Invalid<DraftSpot>($"'{name}' is no name for a draft: a few plain words, {MostDraftName} characters at most, none of them /, *, ?, {{ or }}, "
                                     + "and no message's key.")
                : new FsResult<DraftSpot>.Ok(new DraftSpot(mailbox, name, null, null));
    }

    private async Task<FsResult<DraftSpot>> NotADraftsAsync(IndexedMailbox mailbox, string path, bool isUnderDrafts, CancellationToken ct)
    {
        if (isUnderDrafts)
        {
            return Fail<DraftSpot>(ToolError.Codes.UnsupportedOperation,
                $"A draft is a directory that holds {DraftFile.Name}, and the files that go with it in {MailNode.Attachments.Name}/: '{path}' is neither.",
                HowToDraft(mailbox));
        }

        if (!(await ResolveAsync(path, ct)).TryGetValue(out var node, out _) || MessageOf(node) is not { It: { IsDraft: true } it })
        {
            return Fail<DraftSpot>(ToolError.Codes.UnsupportedOperation, $"'{path}' is not written: of the mail, only drafts are.", HowToDraft(mailbox));
        }

        return (await DraftsInAsync(mailbox, await TreeAsync(mailbox, ct), ct)).FirstOrDefault(draft => draft.It.Number == it.Number) is { } ours
            ? Fail<DraftSpot>(ToolError.Codes.UnsupportedOperation, $"'{path}' is a draft that is written in its own place.",
                $"Write {MountPoint}/{DraftPathOf(ours)}/{DraftFile.Name}.")
            : Fail<DraftSpot>(ToolError.Codes.UnsupportedOperation,
                $"'{path}' was begun in Outlook. Written here it would lose how it was laid out there, so it is its person's to finish.",
                $"To write another with what it says: {HowToDraft(mailbox)}");
    }

    private string HowToDraft(IndexedMailbox mailbox) =>
        $"Create {MountPoint}/{mailbox.Directory}/{DraftsName}/<a name for it>/{DraftFile.Name}, as:\n{DraftFile.Example}";

    private static string AwayFor(DraftSpot spot) => spot.Draft is null
        ? $"Outlook could not be reached, and whether it made the draft '{spot.Name}' is not known: list the mailbox's drafts before writing it again."
        : $"Outlook could not be reached, so whether the draft '{spot.Name}' was changed is not known: read it before writing it again.";

    private async Task<FsResult<string>> WriteDraftAsync(DraftSpot spot, string content, bool overwrite, CancellationToken ct)
    {
        if (spot.IsThere && !overwrite)
        {
            return Fail<string>(ToolError.Codes.AlreadyExists, $"There is a draft '{spot.Name}' already.",
                "Edit it, write it whole with overwrite, or give the new one another name.");
        }

        if (!DraftFile.Parse(content).TryGetValue(out var what, out var wrong))
        {
            return new FsResult<string>.Err(wrong);
        }

        return spot.Of.Ended ? SignInEnded<string>(spot.Of) : await AskedAsync(spot.Of, AwayFor(spot), () => KeptAsync(spot, what, asRead: null, ct));
    }

    // The draft as `what` has it, and what its person is to know of it.
    private async Task<FsResult<string>> KeptAsync(DraftSpot spot, DraftFile what, WrittenDraft? asRead, CancellationToken ct)
    {
        WrittenDraft written;
        if (spot.Draft is { Written: { } draft })
        {
            if (what.Answers is { } other && other != draft.Answers)
            {
                return Invalid<string>(draft.Answers is { } first
                    ? $"'{spot.Name}' answers {MailNames.KeyOf(first)}, and a draft goes on answering what it was begun for. Begin another for {MailNames.KeyOf(other)}."
                    : $"'{spot.Name}' was begun as a message of its own, and cannot become an answer. Begin another draft for {MailNames.KeyOf(other)}.");
            }

            written = await drafts.WriteAsync(_reader!, spot.Of, draft, what, asRead, ct);
        }
        else
        {
            var answered = what.Answers is { } number ? await index.MessageAsync(_reader!, spot.Of.Id, number, ct) : null;
            if (what.Answers is { } asked && answered is not { FolderId: not null, IsDraft: false })
            {
                return Fail<string>(ToolError.Codes.NotFound, answered is { IsDraft: true, FolderId: not null }
                    ? $"{MailNames.KeyOf(asked)} is a draft itself, and there is nobody to answer yet."
                    : $"{MailNames.KeyOf(asked)} is no message of {MountPoint}/{spot.Of.Directory}, so there is nothing to answer.");
            }

            written = await drafts.BeginAsync(_reader!, spot.Of, spot.Name, what, answered, ct);
        }

        return written is { End: ChangeEnd.Done, File: { } file }
            ? new FsResult<string>.Ok(
                (file.To, file.Cc, file.Bcc) is ({ Count: 0 }, { Count: 0 }, { Count: 0 })
                    ? $"It goes to nobody yet. It is among the drafts in Outlook too. Nothing was sent."
                    : $"It is to {AddressText.Written([.. file.To ?? [], .. file.Cc ?? [], .. file.Bcc ?? []])}, about '{file.Subject}'. It is among the "
                      + $"drafts in Outlook too. Nothing was sent{(_isUnattended
                          ? ". If it is to be sent, run its ./send last, with what this turn did written beside that call: there may be nobody to answer what it asks, "
                            + "and the turn ends there."
                          : ": run its ./send only if they told you to send it, and else say that it waits there.")}")
            : new FsResult<string>.Err(WhyNotWritten(spot, written.End));
    }

    private static ToolErrorResult WhyNotWritten(DraftSpot spot, ChangeEnd end) => end switch
    {
        ChangeEnd.Changed => ToolError.Result(ToolError.Codes.UnsupportedOperation,
            $"The draft '{spot.Name}' was changed in Outlook since it was written here, and is left as it is there.",
            $"Read its {DraftFile.Name} for what it says now. Its person finishes it in Outlook; to write something else, begin another draft."),
        ChangeEnd.Gone when spot.Draft is null => ToolError.Result(ToolError.Codes.NotFound, "The message to answer is no longer in the mailbox."),
        ChangeEnd.Gone => ToolError.Result(ToolError.Codes.NotFound, $"'{spot.Name}' is a draft no more: it was sent, or thrown away."),
        _ => ToolError.Result(ToolError.Codes.UnsupportedOperation, $"Outlook would not take '{spot.File ?? spot.Name}' as it is.")
    };

    private async Task<FsResult<string>> AttachAsync(DraftSpot spot, byte[] bytes, bool overwrite, CancellationToken ct)
    {
        if (TooLarge(spot, bytes.Length) is { } tooLarge)
        {
            return new FsResult<string>.Err(tooLarge);
        }

        if (!(await InstandingAsync(spot, overwrite, ct)).TryGetValue(out var standing, out var refused))
        {
            return new FsResult<string>.Err(refused);
        }

        return await AskedAsync<string>(spot.Of, $"Outlook could not be reached, so whether {spot.File} is attached is not known: list {MailNode.Attachments.Name}/.",
            async () => await drafts.AttachAsync(_reader!, spot.Of, spot.Draft!.Written!, spot.File!, bytes, standing.File, ct) is var end and not ChangeEnd.Done
                ? new FsResult<string>.Err(WhyNotWritten(spot, end))
                : new FsResult<string>.Ok($"It goes with the draft '{spot.Name}'."));
    }

    // The file of that name that goes with the draft already, or why it may not be put over.
    private async Task<FsResult<Standing>> InstandingAsync(DraftSpot spot, bool overwrite, CancellationToken ct)
    {
        if (spot.Of.Ended)
        {
            return SignInEnded<Standing>(spot.Of);
        }

        if (!(await AttachedAsync(spot.Draft!, ct)).TryGetValue(out var attached, out var failed))
        {
            return new FsResult<Standing>.Err(failed);
        }

        var standing = attached.FirstOrDefault(file => file.Name.Equals(spot.File, StringComparison.OrdinalIgnoreCase));
        return standing is not null && !overwrite
            ? Fail<Standing>(ToolError.Codes.AlreadyExists, $"{standing.Name} goes with '{spot.Name}' already.", "Put the new one over it with overwrite.")
            : new FsResult<Standing>.Ok(new Standing(standing));
    }

    private ToolErrorResult? TooLarge(DraftSpot spot, long bytes)
    {
        var most = spot.File is null ? MostDraftBytes : drafts.MostFileBytes(_reader!, spot.Of);
        return bytes <= most ? null
            : ToolError.Result(ToolError.Codes.InvalidArgument,
                $"'{spot.File ?? DraftFile.Name}' is over {MailPages.SizeOf(most)}, the most a {(spot.File is null ? "draft's text" : "file that goes with a message")} may be.",
                spot.File is null ? null : "Make it smaller, or put it where the person can share a link to it.");
    }

    private async Task<FsResult<FsRemoveResult>> DetachAsync(MailNode.Attachment attachment, string path, CancellationToken ct)
    {
        var (mailbox, _, it) = attachment.Holding;
        return mailbox.Ended
            ? SignInEnded<FsRemoveResult>(mailbox)
            : await AskedAsync(mailbox, $"Outlook could not be reached, so whether '{path}' still goes with the draft is not known.", async () =>
                await drafts.DetachAsync(_reader!, mailbox, attachment.Holding.Written!, attachment.File, ct) is ChangeEnd.Done
                    ? new FsResult<FsRemoveResult>.Ok(new FsRemoveResult
                    {
                        Status = "success", Message = "It goes with the draft no more. Where it was copied from it is as it was.", OriginalPath = path, TrashPath = ""
                    })
                    : Gone<FsRemoveResult>(it));
    }

    // Draft: null where there is none of that name yet. File: null for its draft.md.
    private sealed record DraftSpot(IndexedMailbox Of, string Name, MailNode.Message? Draft, string? File)
    {
        public bool IsThere => Draft is not null;
    }

    private sealed record Standing(AttachedFile? File);

    // Where a file copied into a draft goes once all of it has come.
    private sealed class DraftPlace(MailFileSystem mail, DraftSpot spot) : IArrivalPlace
    {
        public string Key => $"{spot.Of.Id}/{spot.Name}/{spot.File}";

        public async Task<ToolErrorResult?> RefusalAsync(BlobPart part, ReadOnlyMemory<byte> bytes, CancellationToken ct) =>
            mail.TooLarge(spot, part.Offset + bytes.Length) is { } tooLarge ? tooLarge
            : part.Offset > 0 || part.Last || spot.File is null ? null
            : (await mail.InstandingAsync(spot, part.Overwrite, ct)).TryGetValue(out _, out var refused) ? null
            : refused;

        public async Task<ToolErrorResult?> PlaceAsync(BlobPart part, string file, CancellationToken ct)
        {
            var bytes = await File.ReadAllBytesAsync(file, ct);
            if (spot.File is null && TextFile.Of(bytes) is null)
            {
                return ToolError.Result(ToolError.Codes.InvalidArgument, TextFile.NotText(part.Path));
            }

            return (spot.File is null
                    ? await mail.WriteDraftAsync(spot, TextFile.Of(bytes)!, part.Overwrite, ct)
                    : await mail.AttachAsync(spot, bytes, part.Overwrite, ct)).TryGetValue(out _, out var refused)
                ? null
                : refused;
        }

        // There would be a message with half a file.
        public Task<FsResult<FsBlobWriteResult>> WriteAsync(BlobPart part, byte[] bytes, CancellationToken ct) =>
            Task.FromResult(Fail<FsBlobWriteResult>(ToolError.Codes.UnsupportedOperation,
                $"'{part.Path}' takes a file only from an agent that says which part of it is the last."));
    }
}
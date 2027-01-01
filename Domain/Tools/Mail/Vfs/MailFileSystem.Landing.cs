using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.Files;
using Domain.Tools.Mail.Drafting;
using Domain.Tools.Mail.Filing;

namespace Domain.Tools.Mail.Vfs;

// Where what is filed goes: a mail folder by its path, made with those above it where it is not there.
public sealed partial class MailFileSystem
{
    // What the mailbox's own folders are called in English, as `folder_role` and a model's memory of Outlook have them. Made
    // by that name in a mailbox that calls its own otherwise, one would be taken for the other.
    private static readonly IReadOnlyDictionary<string, MailFolderRole> _rolesByName =
        new Dictionary<string, MailFolderRole>(StringComparer.OrdinalIgnoreCase)
        {
            ["Inbox"] = MailFolderRole.Inbox,
            ["Drafts"] = MailFolderRole.Drafts,
            ["Sent"] = MailFolderRole.Sent,
            ["Sent Items"] = MailFolderRole.Sent,
            ["Archive"] = MailFolderRole.Archive,
            ["Junk"] = MailFolderRole.Junk,
            ["Junk Email"] = MailFolderRole.Junk,
            ["Spam"] = MailFolderRole.Junk,
            ["Deleted"] = MailFolderRole.Deleted,
            ["Deleted Items"] = MailFolderRole.Deleted,
            ["Trash"] = MailFolderRole.Deleted,
            ["Outbox"] = MailFolderRole.Outbox
        };

    // Place: null at the top. Made: the operation that made it, or null where it was there.
    private sealed record Landing(MailPlace? Place, MailOperation? Made);

    public override string DescribeMakeDirectory =>
        $"Make a mail folder, <mailbox>/{FoldersName}/<name>, with those above it that are not there. The answer says how to undo it.";

    public override async Task<FsResult<FsMakeDirectoryResult>> MakeDirectoryAsync(string path, CancellationToken ct)
    {
        if (!(await LinkedAsync(ct)).TryGetValue(out var linked, out var none))
        {
            return new FsResult<FsMakeDirectoryResult>.Err(none);
        }

        if (linked.Mailboxes.FirstOrDefault(one => FolderSegments(one, path) is { Length: > 0 }) is not { } mailbox)
        {
            return Fail<FsMakeDirectoryResult>(ToolError.Codes.UnsupportedOperation, $"'{path}' was not made: the directories made here are mail folders.",
                $"One goes under {MountPoint}/<mailbox>/{FoldersName}/. A draft's directory is made with its {DraftFile.Name}.");
        }

        return (await LandingAsync(mailbox, FolderSegments(mailbox, path)!, mayMake: true, ct)).TryGetValue(out var landing, out var failed)
            ? landing.Made is { } made
                ? new FsResult<FsMakeDirectoryResult>.Ok(new FsMakeDirectoryResult
                {
                    Status = "created", Path = path, Note = $"It is at {FolderPathOf(mailbox, landing.Place!)}. {UndoOf(mailbox, made)}"
                })
                : FsError.AlreadyExists<FsMakeDirectoryResult>(MakeDirectoryTool.AlreadyExistsMessage(FolderPathOf(mailbox, landing.Place!)))
            : new FsResult<FsMakeDirectoryResult>.Err(failed);
    }

    // The mail folder these segments lead to. Nothing is asked of the provider for one that is there.
    private async Task<FsResult<Landing>> LandingAsync(
        IndexedMailbox mailbox, IReadOnlyList<string> segments, bool mayMake, CancellationToken ct)
    {
        var tree = await TreeAsync(mailbox, ct);
        var (above, named) = tree.Locate(segments);
        if (named == segments.Count)
        {
            return new FsResult<Landing>.Ok(new Landing(above, null));
        }

        var names = segments.Skip(named).Select(MailNames.FolderNameOf).ToList();
        if (WhyNotMade(mailbox, tree, segments, named, mayMake) is { } refused)
        {
            return new FsResult<Landing>.Err(refused);
        }

        return (await MakeAsync(mailbox, above, names, ct)).TryGetValue(out var made, out var failed)
            ? new FsResult<Landing>.Ok(new Landing(
                (await TreeAsync(mailbox, ct)).Locate(segments.Take(named).Concat(names.Select(MailNames.FolderSegment))).Place, made))
            : new FsResult<Landing>.Err(failed);
    }

    private ToolErrorResult? WhyNotMade(IndexedMailbox mailbox, MailTree tree, IReadOnlyList<string> segments, int named, bool mayMake)
    {
        var path = string.Join('/', segments);
        if (!mayMake)
        {
            return ToolError.Result(ToolError.Codes.NotFound, $"There is no mail folder {path}.", $"With createDirectories it is made. {FoldersOf(tree)}");
        }

        if (segments.Skip(named).Select(segment => WhyNoName(MailNames.FolderNameOf(segment))).OfType<string>().FirstOrDefault() is { } unusable)
        {
            return ToolError.Result(ToolError.Codes.InvalidArgument, unusable);
        }

        return named == 0 && _rolesByName.TryGetValue(MailNames.FolderNameOf(segments[0]), out var role)
                          && tree.Folders.FirstOrDefault(place => place.Folder.Role == role) is { } own
            ? ToolError.Result(ToolError.Codes.NotFound, $"There is no mail folder {path}: this mailbox calls that one {own.Path}.",
                $"It is {FolderPathOf(mailbox, own)}.")
            : null;
    }

    // Folders, each in the one before it and the first in `above`.
    private async Task<FsResult<MailOperation>> MakeAsync(
        IndexedMailbox mailbox, MailPlace? above, IReadOnlyList<string> names, CancellationToken ct)
    {
        if (mailbox.Ended)
        {
            return SignInEnded<MailOperation>(mailbox);
        }

        var whole = string.Join('/', names.Select(MailNames.FolderSegment).Prepend(above?.Path).OfType<string>());
        var operation = await filing.MakeFoldersAsync(
            _reader!, mailbox.Id, $"new folder {whole}", MailFolderSteps.NumberOf(above), names, within: null, ct);
        var partly = operation?.Of(MailStepState.Done) > 0 ? $"Part of it was made. {UndoOf(mailbox, operation)}" : null;
        return operation switch
        {
            null => Fail<MailOperation>(ToolError.Codes.NotFound, NoLongerLinked),
            { EndedAt: null } => new FsResult<MailOperation>.Err(GoingOnWith(mailbox, operation)),
            { StoppedBy: MailStop.SignInEnded } => SignInEnded<MailOperation>(mailbox),
            { StoppedBy: MailStop.Refused } => Fail<MailOperation>(ToolError.Codes.UnsupportedOperation,
                $"Outlook would not make the mail folder {whole}: its name may be taken there by now, or be none it accepts.", partly),
            { StoppedBy: not null } => Fail<MailOperation>(ToolError.Codes.TransientDependency,
                $"Outlook could not be reached, so the mail folder {whole} was not made.", partly),
            _ => new FsResult<MailOperation>.Ok(operation)
        };
    }

    // The segments of a path that stand under its own mailbox's folders/. Null for a path anywhere else.
    private static string[]? FolderSegments(IndexedMailbox mailbox, string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var directory, FoldersName, .. var under]
        && directory.Equals(mailbox.Directory, StringComparison.OrdinalIgnoreCase)
        && !under.Any(segment => segment is "." or "..")
            ? under
            : null;

    private string FolderPathOf(IndexedMailbox mailbox, MailPlace place) => $"{MountPoint}/{mailbox.Directory}/{FoldersName}/{place.Path}";

    // What was done, and what puts it back: the folder made for it as well, which goes once it is empty again.
    private string DoneBy(IndexedMailbox mailbox, MailOperation operation, Landing landing) => landing.Made is { } made
        ? $"The mail folder {landing.Place!.Path} was made for it. Undo both with ./{MailAction.UndoName} "
          + $"{MailNames.OperationOf(operation.Number)} {MailNames.OperationOf(made.Number)} in {MountPoint}/{mailbox.Directory}."
        : UndoOf(mailbox, operation);

    // A refusal of what was to go into a folder made for it, which is there and empty.
    private FsResult<T> Beside<T>(FsResult<T> answer, IndexedMailbox mailbox, Landing landing) where T : class =>
        answer.TryGetValue(out _, out var refused) || landing.Made is not { } made
            ? answer
            : new FsResult<T>.Err(refused with
            {
                Hint = MailStanding.Joined(refused.Hint, $"The mail folder {landing.Place!.Path} was made for it and is empty. {UndoOf(mailbox, made)}")
            });
}
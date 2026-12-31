using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;

namespace Domain.Tools.Mail.Vfs;

// One message moved and removed as its directory. Nothing here deletes for good.
public sealed partial class MailFileSystem
{
    public override async Task<FsResult<FsMoveResult>> MoveAsync(
        string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (!(await ResolveAsync(sourcePath, ct)).TryGetValue(out var node, out var refused))
        {
            return new FsResult<FsMoveResult>.Err(refused);
        }

        if (Unmovable<FsMoveResult>(node, sourcePath) is { } unmovable)
        {
            return unmovable;
        }

        var message = (MailNode.Message)node;
        if (!(await DestinationAsync(message, destinationPath, ct)).TryGetValue(out var place, out var nowhere))
        {
            return new FsResult<FsMoveResult>.Err(nowhere);
        }

        return (await PutAsync(message, place, $"move to {place.Path}", ct)).TryGetValue(out var undo, out var failed)
            ? new FsResult<FsMoveResult>.Ok(new FsMoveResult
            {
                Status = "ok",
                Message = $"In {place.Path}.",
                Source = sourcePath,
                Destination = destinationPath,
                Note = $"It is at {MountPoint}/{PathOf(message.Of, place, message.It, await ZoneAsync(ct))}. {undo}"
            })
            : new FsResult<FsMoveResult>.Err(failed);
    }

    public override async Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct)
    {
        if (!(await ResolveAsync(path, ct)).TryGetValue(out var node, out var refused))
        {
            return new FsResult<FsRemoveResult>.Err(refused);
        }

        if (Unmovable<FsRemoveResult>(node, path) is { } unmovable)
        {
            return unmovable;
        }

        var message = (MailNode.Message)node;
        if (message.Place.Folder.Role == MailFolderRole.Deleted)
        {
            return Invalid<FsRemoveResult>(
                $"{MailNames.KeyOf(message.It.Number)} is in {message.Place.Path} already, and nothing here deletes for good: its person does "
                + "that in Outlook.");
        }

        if ((await TreeAsync(message.Of, ct)).Folders.FirstOrDefault(place => place.Folder.Role == MailFolderRole.Deleted) is not { } deleted)
        {
            return Fail<FsRemoveResult>(ToolError.Codes.UnsupportedOperation, "This mailbox has no folder for what is deleted, so nothing was.");
        }

        return (await PutAsync(message, deleted, "remove", ct)).TryGetValue(out var undo, out var failed)
            ? new FsResult<FsRemoveResult>.Ok(new FsRemoveResult
            {
                Status = "success",
                Message = $"In {deleted.Path}, not deleted for good.",
                OriginalPath = path,
                TrashPath = "",
                Note = undo
            })
            : new FsResult<FsRemoveResult>.Err(failed);
    }

    // A message may leave as a copy of what it holds, and goes to the deleted ones then; a part of it stays with it.
    public override async Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct) =>
        !(await ResolveAsync(path, ct)).TryGetValue(out var node, out var refused) ? new FsResult<FsMoveOutCheckResult>.Err(refused)
        : Unmovable<FsMoveOutCheckResult>(node, path) ?? FsMoveOutCheckResult.Allow(path);

    // One message put in one folder, and how it is undone.
    private async Task<FsResult<string>> PutAsync(MailNode.Message message, MailPlace place, string what, CancellationToken ct)
    {
        var (mailbox, _, it) = message;
        var key = MailNames.KeyOf(it.Number);
        if (mailbox.Ended)
        {
            return Fail<string>(ToolError.Codes.Authentication,
                $"The sign-in of {MountPoint}/{mailbox.Directory} has ended, so nothing in it can be changed.", WhereToLink);
        }

        if (it.FolderId == place.Folder.Id)
        {
            return Invalid<string>($"{key} is in {place.Path} already.");
        }

        var operation = await filing.BeginAsync(
            _reader!, mailbox.Id, what, [new MailStep(it.Number, MailAspect.Folder, it.FolderId!.Value, place.Folder.Id)], within: null, ct);
        return operation switch
        {
            null => Fail<string>(ToolError.Codes.NotFound, "The mailbox is linked no more."),
            _ when operation.Of(MailStepState.Done) == 1 =>
                new FsResult<string>.Ok($"Undo it with ./undo {MailNames.OperationOf(operation.Number)} in {MountPoint}/{mailbox.Directory}."),
            { EndedAt: null } => Fail<string>(ToolError.Codes.Timeout,
                $"Outlook puts it off, and {MailNames.OperationOf(operation.Number)} goes on trying: it says when it is done.",
                $"See {MountPoint}/{mailbox.Directory}/{MailNames.OperationsName}/{MailNames.OperationOf(operation.Number)}.json."),
            { StoppedBy: MailStop.SignInEnded } => Fail<string>(ToolError.Codes.Authentication,
                $"The sign-in of {MountPoint}/{mailbox.Directory} has ended, so {key} was not moved.", WhereToLink),
            { StoppedBy: not null } => Fail<string>(ToolError.Codes.TransientDependency, $"Outlook could not be reached, so {key} was not moved."),
            _ when operation.Of(MailStepState.FolderGone) == 1 => Fail<string>(ToolError.Codes.NotFound, $"{place.Path} is no longer there."),
            _ when operation.Of(MailStepState.MessageGone) == 1 => Gone<string>(it),
            _ when operation.Of(MailStepState.ChangedSince) == 1 => Fail<string>(ToolError.Codes.NotFound,
                $"{key} was moved by somebody meanwhile, and was left there.", "Its key finds it where it is now."),
            _ => Fail<string>(ToolError.Codes.UnsupportedOperation, $"Outlook refuses to move {key}.")
        };
    }

    // The folder a message's new path names: the folder itself, or its own name in it.
    private async Task<FsResult<MailPlace>> DestinationAsync(MailNode.Message message, string path, CancellationToken ct)
    {
        var key = MailNames.KeyOf(message.It.Number);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments is not [var directory, FoldersName, .. var under]
            || !directory.Equals(message.Of.Directory, StringComparison.OrdinalIgnoreCase))
        {
            return Invalid<MailPlace>(
                $"A message goes from one mail folder to another of its own mailbox: {MountPoint}/{message.Of.Directory}/{FoldersName}/<folder>/{key}.");
        }

        var tree = await TreeAsync(message.Of, ct);
        var (place, named) = tree.Locate(under);
        return (place, under[named..]) switch
        {
            ({ } found, []) => new FsResult<MailPlace>.Ok(found),
            ({ } found, [var name]) when MailNames.NumberIn(name) == message.It.Number => new FsResult<MailPlace>.Ok(found),
            _ => Fail<MailPlace>(ToolError.Codes.NotFound,
                $"There is no mail folder at {FileSystemResolution.ToVirtualPath(MountPoint, path)}, and a message keeps its own name wherever it goes.",
                place is null
                    ? FoldersOf(tree)
                    : $"To put it in {place.Path}, move it to {MountPoint}/{message.Of.Directory}/{FoldersName}/{place.Path}/{key}. {FoldersOf(tree)}")
        };
    }

    // Why this is no whole message, which is all that moves; null for one.
    private static FsResult<T>? Unmovable<T>(MailNode node, string path) where T : class => node switch
    {
        MailNode.Message => null,
        MailNode.Folder => Fail<T>(ToolError.Codes.UnsupportedOperation, $"'{path}' is a mail folder: only messages are moved and removed here."),
        MailNode.Action action => ExecutableOnly<T>(path, action.Name),
        _ when MessageOf(node) is { } whole => Fail<T>(ToolError.Codes.UnsupportedOperation,
            $"'{path}' is part of a message, and is not moved or removed alone.",
            $"Move or remove the whole message, {MailNames.KeyOf(whole.It.Number)}, by its directory. To have this file somewhere else too, copy it."),
        _ => ReadOnly<T>(path)
    };
}
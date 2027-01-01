using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Filing;

namespace Domain.Tools.Mail.Vfs;

// One message, or one mail folder with all it holds, moved and removed as its directory. Nothing here deletes for good.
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

        if (node is MailNode.Message { Written: not null })
        {
            return Fail<FsMoveResult>(ToolError.Codes.UnsupportedOperation, "A draft keeps its name and stays among the drafts until it is sent.",
                "The name is seen here alone, never by whom it is sent to: leave it as it is. To throw the draft away, remove it.");
        }

        if (node is MailNode.Folder folder)
        {
            return await MoveFolderAsync(folder, sourcePath, destinationPath, ct);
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

        if (node is MailNode.Attachment { Holding.Written: not null } attachment)
        {
            return await DetachAsync(attachment, path, ct);
        }

        if (node is MailNode.Contact)
        {
            return await RemoveContactAsync(path, ct);
        }

        if (node is MailNode.Rule rule)
        {
            var said = await RuleTextAsync(rule, ct);
            return (await ChangeRuleAsync(new AskedCall(FileSystemOperations.Delete, path), ct)).Map(gone => new FsRemoveResult
            {
                Status = "success", Message = gone.Note, OriginalPath = path, TrashPath = "", Note = $"To have it again, create it with:\n{said}"
            });
        }

        if (Unmovable<FsRemoveResult>(node, path) is { } unmovable)
        {
            return unmovable;
        }

        var (mailbox, place) = node is MailNode.Folder folder ? (folder.Of, folder.Place) : InTheTree((MailNode.Message)node);
        if (place.IsWithin(MailFolderRole.Deleted))
        {
            return Invalid<FsRemoveResult>(
                $"'{path}' is among the deleted items already, and nothing here deletes for good: its person does that in Outlook.");
        }

        var tree = await TreeAsync(mailbox, ct);
        if (tree.Deleted is not { } deleted)
        {
            return Fail<FsRemoveResult>(ToolError.Codes.UnsupportedOperation, "This mailbox has no folder for what is deleted, so nothing was.");
        }

        return (node is MailNode.Message message
                ? await PutAsync(message, deleted, "remove", ct)
                : await ChangeFolderAsync(mailbox, place, $"remove folder {place.Path}", MailFolderSteps.ThrowAway(tree, place, deleted), ct))
            .TryGetValue(out var undo, out var failed)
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
        : Unmovable<FsMoveOutCheckResult>(node, path)
          ?? (node is MailNode.Folder
              ? Fail<FsMoveOutCheckResult>(ToolError.Codes.UnsupportedOperation, $"'{path}' is a mail folder, and stays in its mailbox.",
                  "To have what it holds somewhere else too, copy the messages.")
              : FsMoveOutCheckResult.Allow(path));

    // One message put in one folder, and how it is undone.
    private async Task<FsResult<string>> PutAsync(MailNode.Message message, MailPlace place, string what, CancellationToken ct)
    {
        var (mailbox, _, it) = message;
        var key = MailNames.KeyOf(it.Number);
        if (mailbox.Ended)
        {
            return SignInEnded<string>(mailbox);
        }

        if (it.FolderId == place.Folder.Id)
        {
            return Invalid<string>($"{key} is in {place.Path} already.");
        }

        var operation = await filing.BeginAsync(
            _reader!, mailbox.Id, what, [new MailStep(it.Number, MailAspect.Folder, it.FolderId!.Value, place.Folder.Id)], within: null, ct);
        return operation switch
        {
            null => Fail<string>(ToolError.Codes.NotFound, NoLongerLinked),
            _ when operation.Of(MailStepState.Done) == 1 => new FsResult<string>.Ok(UndoOf(mailbox, operation)),
            { EndedAt: null } => GoingOn(mailbox, operation),
            { StoppedBy: MailStop.SignInEnded } => SignInEnded<string>(mailbox),
            { StoppedBy: not null } => Fail<string>(ToolError.Codes.TransientDependency, $"Outlook could not be reached, so {key} was not moved."),
            _ when operation.Of(MailStepState.FolderGone) == 1 => Fail<string>(ToolError.Codes.NotFound, $"{place.Path} is no longer there."),
            _ when operation.Of(MailStepState.Gone) == 1 => Gone<string>(it),
            _ when operation.Of(MailStepState.ChangedSince) == 1 => Fail<string>(ToolError.Codes.NotFound,
                $"{key} was moved by somebody meanwhile, and was left there.", "Its key finds it where it is now."),
            _ => Fail<string>(ToolError.Codes.UnsupportedOperation, $"Outlook refuses to move {key}.")
        };
    }

    private async Task<FsResult<FsMoveResult>> MoveFolderAsync(MailNode.Folder folder, string from, string to, CancellationToken ct)
    {
        var (mailbox, place) = folder;
        var tree = await TreeAsync(mailbox, ct);
        var within = $"{MountPoint}/{mailbox.Directory}/{FoldersName}";
        if (to.Split('/', StringSplitOptions.RemoveEmptyEntries) is not [var directory, FoldersName, .. var above, var last]
            || !directory.Equals(mailbox.Directory, StringComparison.OrdinalIgnoreCase))
        {
            return Invalid<FsMoveResult>($"A mail folder goes from one place to another of its own mailbox: {within}/<folder>/{place.Path.Split('/')[^1]}.");
        }

        var (parent, named) = tree.Locate(above);
        if (named < above.Length)
        {
            return Fail<FsMoveResult>(ToolError.Codes.NotFound, $"There is no mail folder {string.Join('/', above)} to put it in.",
                $"Make it first, with ./{MailAction.NewFolderName} in {MountPoint}/{mailbox.Directory}. {FoldersOf(tree)}");
        }

        var name = MailNames.FolderNameOf(last);
        if (WhyNoName(name) is { } unusable)
        {
            return Invalid<FsMoveResult>(unusable);
        }

        if (parent?.Upwards.Contains(place) == true)
        {
            return Invalid<FsMoveResult>($"{place.Path} cannot go inside itself, so nothing was moved.");
        }

        if (MailFolderSteps.IsTaken(tree, parent, name, but: place))
        {
            return Fail<FsMoveResult>(ToolError.Codes.AlreadyExists, $"There is a mail folder {string.Join('/', above.Append(last))} already.",
                $"To put {place.Path} inside it, move it to {within}/{string.Join('/', above.Append(last))}/{place.Path.Split('/')[^1]}. To make them "
                + $"one, run ./{MailAction.MoveName} --{MailAction.To} \"{string.Join('/', above.Append(last))}\" --{MailAction.Where} \"folder = '{place.Path.Replace("'", "''")}'\" "
                + $"in {MountPoint}/{mailbox.Directory}, and remove the empty one.");
        }

        var steps = MailFolderSteps.Place(tree, place, parent, name);
        var becomes = string.Join('/', new[] { parent?.Path, MailNames.FolderSegment(name) }.OfType<string>());
        return steps.Count == 0
            ? Invalid<FsMoveResult>($"{place.Path} is there already.")
            : (await ChangeFolderAsync(mailbox, place, $"move folder {place.Path} to {becomes}", steps, ct)).TryGetValue(out var undo, out var failed)
                ? new FsResult<FsMoveResult>.Ok(new FsMoveResult
                {
                    Status = "ok",
                    Message = $"It is {becomes} now, with all it holds.",
                    Source = from,
                    Destination = to,
                    Note = undo
                })
                : new FsResult<FsMoveResult>.Err(failed);
    }

    // One folder's steps made, and how they are undone.
    private async Task<FsResult<string>> ChangeFolderAsync(
        IndexedMailbox mailbox, MailPlace place, string what, IReadOnlyList<MailStep> steps, CancellationToken ct)
    {
        if (mailbox.Ended)
        {
            return SignInEnded<string>(mailbox);
        }

        var operation = await filing.BeginAsync(_reader!, mailbox.Id, what, steps, within: null, ct);
        var partly = operation?.Of(MailStepState.Done) > 0
            ? $"Part of it was done. {UndoOf(mailbox, operation)}"
            : null;
        return operation switch
        {
            null => Fail<string>(ToolError.Codes.NotFound, NoLongerLinked),
            _ when operation.Of(MailStepState.Done) == steps.Count => new FsResult<string>.Ok(UndoOf(mailbox, operation)),
            { EndedAt: null } => GoingOn(mailbox, operation),
            { StoppedBy: MailStop.SignInEnded } => SignInEnded<string>(mailbox),
            { StoppedBy: not null } => Fail<string>(ToolError.Codes.TransientDependency,
                $"Outlook could not be reached, so {place.Path} was not changed as asked.", partly),
            _ when operation.Of(MailStepState.Refused) > 0 => Fail<string>(ToolError.Codes.UnsupportedOperation,
                $"Outlook refuses to change {place.Path} so: the name may be taken there by now.", partly),
            _ => Fail<string>(ToolError.Codes.NotFound,
                $"{place.Path} or where it was to go was changed by somebody meanwhile, so it was left there.", partly ?? "List the folders again.")
        };
    }

    private string UndoOf(IndexedMailbox mailbox, MailOperation operation) =>
        $"Undo it with ./{MailAction.UndoName} {MailNames.OperationOf(operation.Number)} in {MountPoint}/{mailbox.Directory}.";

    private FsResult<string> GoingOn(IndexedMailbox mailbox, MailOperation operation) => new FsResult<string>.Err(GoingOnWith(mailbox, operation));

    private ToolErrorResult GoingOnWith(IndexedMailbox mailbox, MailOperation operation) => ToolError.Result(ToolError.Codes.Timeout,
        $"Outlook puts it off, and {MailNames.OperationOf(operation.Number)} goes on trying: it says when it is done.",
        $"See {MountPoint}/{mailbox.Directory}/{MailNames.OperationsName}/{MailNames.OperationOf(operation.Number)}{OperationEnding}.");

    private FsResult<T> SignInEnded<T>(IndexedMailbox mailbox) where T : class => Fail<T>(ToolError.Codes.Authentication,
        $"The sign-in of {MountPoint}/{mailbox.Directory} has ended, so nothing in it can be changed.", WhereToLink);

    private static (IndexedMailbox Of, MailPlace Place) InTheTree(MailNode.Message message) => (message.Of, message.Place);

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

    // Why this neither moves nor goes; null for a whole message, and for a folder its person made.
    private static FsResult<T>? Unmovable<T>(MailNode node, string path) where T : class => node switch
    {
        MailNode.Message => null,
        MailNode.Folder { Place.Folder.IsOwn: false } => null,
        MailNode.Folder => Fail<T>(ToolError.Codes.UnsupportedOperation,
            $"'{path}' is one of the mailbox's own folders, which are never renamed, moved or removed.", "What is in it can be moved, and folders made in it."),
        MailNode.Action action => ExecutableOnly<T>(path, action.Name),
        MailNode.Send => ExecutableOnly<T>(path, MailNode.Send.Name),
        MailNode.Contact => Fail<T>(ToolError.Codes.UnsupportedOperation, $"'{path}' is a contact, and stays among them.",
            "They are called otherwise by their 'name', which edit changes; what it says is copied by reading it."),
        MailNode.Rule => Fail<T>(ToolError.Codes.UnsupportedOperation, $"'{path}' is a rule of the mailbox, and stays in it.",
            "It is called otherwise by its 'name', which edit changes; what it says is copied by reading it."),
        _ when MessageOf(node) is { Written: { } draft } => Fail<T>(ToolError.Codes.UnsupportedOperation,
            $"'{path}' is part of the draft '{draft.Name}', and is not moved or removed alone.", "Remove the draft's directory to throw it away."),
        _ when MessageOf(node) is { } whole => Fail<T>(ToolError.Codes.UnsupportedOperation,
            $"'{path}' is part of a message, and is not moved or removed alone.",
            $"Move or remove the whole message, {MailNames.KeyOf(whole.It.Number)}, by its directory. To have this file somewhere else too, copy it."),
        _ => ReadOnly<T>(path)
    };
}
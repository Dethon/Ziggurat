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
            return await MoveFolderAsync(folder, sourcePath, destinationPath, createDirectories, ct);
        }

        var message = (MailNode.Message)node;
        if (!(await DestinationAsync(message, destinationPath, createDirectories, ct)).TryGetValue(out var landing, out var nowhere))
        {
            return new FsResult<FsMoveResult>.Err(nowhere);
        }

        var place = landing.Place!;
        var at = $"{MountPoint}/{PathOf(message.Of, place, message.It, await ZoneAsync(ct))}";
        return Beside(await PutAsync(message, place, $"move to {place.Path}", ct), message.Of, landing).Map(operation => new FsMoveResult
        {
            Status = "ok",
            Message = $"In {place.Path}.",
            Source = sourcePath,
            Destination = destinationPath,
            Note = $"It is at {at}. {DoneBy(message.Of, operation, landing)}"
        });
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
            .Map(operation => new FsRemoveResult
            {
                Status = "success",
                Message = $"In {deleted.Path}, not deleted for good.",
                OriginalPath = path,
                TrashPath = "",
                Note = UndoOf(mailbox, operation)
            });
    }

    // A message may leave as a copy of what it holds, and goes to the deleted ones then; a part of it stays with it.
    public override async Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct) =>
        !(await ResolveAsync(path, ct)).TryGetValue(out var node, out var refused) ? new FsResult<FsMoveOutCheckResult>.Err(refused)
        : Unmovable<FsMoveOutCheckResult>(node, path)
          ?? (node is MailNode.Folder
              ? Fail<FsMoveOutCheckResult>(ToolError.Codes.UnsupportedOperation, $"'{path}' is a mail folder, and stays in its mailbox.",
                  "To have what it holds somewhere else too, copy the messages.")
              : FsMoveOutCheckResult.Allow(path));

    // One message put in one folder.
    private async Task<FsResult<MailOperation>> PutAsync(MailNode.Message message, MailPlace place, string what, CancellationToken ct)
    {
        var (mailbox, _, it) = message;
        var key = MailNames.KeyOf(it.Number);
        if (mailbox.Ended)
        {
            return SignInEnded<MailOperation>(mailbox);
        }

        if (it.FolderId == place.Folder.Id)
        {
            return Invalid<MailOperation>($"{key} is in {place.Path} already.");
        }

        var operation = await filing.BeginAsync(
            _reader!, mailbox.Id, what, [new MailStep(it.Number, MailAspect.Folder, it.FolderId!.Value, place.Folder.Id)], within: null, ct);
        return operation switch
        {
            null => Fail<MailOperation>(ToolError.Codes.NotFound, NoLongerLinked),
            _ when operation.Of(MailStepState.Done) == 1 => new FsResult<MailOperation>.Ok(operation),
            { EndedAt: null } => GoingOn(mailbox, operation),
            { StoppedBy: MailStop.SignInEnded } => SignInEnded<MailOperation>(mailbox),
            { StoppedBy: not null } => Fail<MailOperation>(ToolError.Codes.TransientDependency, $"Outlook could not be reached, so {key} was not moved."),
            _ when operation.Of(MailStepState.FolderGone) == 1 => Fail<MailOperation>(ToolError.Codes.NotFound, $"{place.Path} is no longer there."),
            _ when operation.Of(MailStepState.Gone) == 1 => Gone<MailOperation>(it),
            _ when operation.Of(MailStepState.ChangedSince) == 1 => Fail<MailOperation>(ToolError.Codes.NotFound,
                $"{key} was moved by somebody meanwhile, and was left there.", "Its key finds it where it is now."),
            _ => Fail<MailOperation>(ToolError.Codes.UnsupportedOperation, $"Outlook refuses to move {key}.")
        };
    }

    private async Task<FsResult<FsMoveResult>> MoveFolderAsync(
        MailNode.Folder folder, string from, string to, bool mayMake, CancellationToken ct)
    {
        var (mailbox, place) = folder;
        var within = $"{MountPoint}/{mailbox.Directory}/{FoldersName}";
        if (FolderSegments(mailbox, to) is not [.. var above, var last])
        {
            return Invalid<FsMoveResult>($"A mail folder goes from one place to another of its own mailbox: {within}/<folder>/{place.Path.Split('/')[^1]}.");
        }

        var name = MailNames.FolderNameOf(last);
        if (WhyNoName(name) is { } unusable)
        {
            return Invalid<FsMoveResult>(unusable);
        }

        if ((await TreeAsync(mailbox, ct)).Locate(above).Place?.Upwards.Any(one => one.Folder.Id == place.Folder.Id) == true)
        {
            return Invalid<FsMoveResult>($"{place.Path} cannot go inside itself, so nothing was moved.");
        }

        if (!(await LandingAsync(mailbox, above, mayMake, ct)).TryGetValue(out var landing, out var nowhere))
        {
            return new FsResult<FsMoveResult>.Err(nowhere);
        }

        var tree = await TreeAsync(mailbox, ct);
        var parent = landing.Place;
        place = tree.At(place.Folder.Id) ?? place;
        if (MailFolderSteps.IsTaken(tree, parent, name, but: place))
        {
            return Fail<FsMoveResult>(ToolError.Codes.AlreadyExists, $"There is a mail folder {string.Join('/', above.Append(last))} already.",
                $"To put {place.Path} inside it, move it to {within}/{string.Join('/', above.Append(last))}/{place.Path.Split('/')[^1]}. To make them "
                + $"one, move the messages of {within}/{place.Path} there with the pattern \"*\", and remove the empty one.");
        }

        var steps = MailFolderSteps.Place(tree, place, parent, name);
        var becomes = string.Join('/', new[] { parent?.Path, MailNames.FolderSegment(name) }.OfType<string>());
        return steps.Count == 0
            ? Invalid<FsMoveResult>($"{place.Path} is there already.")
            : Beside(await ChangeFolderAsync(mailbox, place, $"move folder {place.Path} to {becomes}", steps, ct), mailbox, landing)
                .Map(operation => new FsMoveResult
                {
                    Status = "ok",
                    Message = $"It is {becomes} now, with all it holds.",
                    Source = from,
                    Destination = to,
                    Note = DoneBy(mailbox, operation, landing)
                });
    }

    // One folder's steps made.
    private async Task<FsResult<MailOperation>> ChangeFolderAsync(
        IndexedMailbox mailbox, MailPlace place, string what, IReadOnlyList<MailStep> steps, CancellationToken ct)
    {
        if (mailbox.Ended)
        {
            return SignInEnded<MailOperation>(mailbox);
        }

        var operation = await filing.BeginAsync(_reader!, mailbox.Id, what, steps, within: null, ct);
        var partly = operation?.Of(MailStepState.Done) > 0
            ? $"Part of it was done. {UndoOf(mailbox, operation)}"
            : null;
        return operation switch
        {
            null => Fail<MailOperation>(ToolError.Codes.NotFound, NoLongerLinked),
            _ when operation.Of(MailStepState.Done) == steps.Count => new FsResult<MailOperation>.Ok(operation),
            { EndedAt: null } => GoingOn(mailbox, operation),
            { StoppedBy: MailStop.SignInEnded } => SignInEnded<MailOperation>(mailbox),
            { StoppedBy: not null } => Fail<MailOperation>(ToolError.Codes.TransientDependency,
                $"Outlook could not be reached, so {place.Path} was not changed as asked.", partly),
            _ when operation.Of(MailStepState.Refused) > 0 => Fail<MailOperation>(ToolError.Codes.UnsupportedOperation,
                $"Outlook refuses to change {place.Path} so: the name may be taken there by now.", partly),
            _ => Fail<MailOperation>(ToolError.Codes.NotFound,
                $"{place.Path} or where it was to go was changed by somebody meanwhile, so it was left there.", partly ?? "List the folders again.")
        };
    }

    private string UndoOf(IndexedMailbox mailbox, MailOperation operation) =>
        $"Undo it with ./{MailAction.UndoName} {MailNames.OperationOf(operation.Number)} in {MountPoint}/{mailbox.Directory}.";

    private FsResult<MailOperation> GoingOn(IndexedMailbox mailbox, MailOperation operation) => new FsResult<MailOperation>.Err(GoingOnWith(mailbox, operation));

    private ToolErrorResult GoingOnWith(IndexedMailbox mailbox, MailOperation operation) => ToolError.Result(ToolError.Codes.Timeout,
        $"Outlook puts it off, and {MailNames.OperationOf(operation.Number)} goes on trying: it says when it is done.",
        $"See {MountPoint}/{mailbox.Directory}/{MailNames.OperationsName}/{MailNames.OperationOf(operation.Number)}{OperationEnding}.");

    private FsResult<T> SignInEnded<T>(IndexedMailbox mailbox) where T : class => Fail<T>(ToolError.Codes.Authentication,
        $"The sign-in of {MountPoint}/{mailbox.Directory} has ended, so nothing in it can be changed.", WhereToLink);

    private static (IndexedMailbox Of, MailPlace Place) InTheTree(MailNode.Message message) => (message.Of, message.Place);

    // The folder a message's new path names: the folder itself, or its own name in it.
    private async Task<FsResult<Landing>> DestinationAsync(MailNode.Message message, string path, bool mayMake, CancellationToken ct)
    {
        var key = MailNames.KeyOf(message.It.Number);
        if (FolderSegments(message.Of, path) is not { } under)
        {
            return Invalid<Landing>(
                $"A message goes from one mail folder to another of its own mailbox: {MountPoint}/{message.Of.Directory}/{FoldersName}/<folder>/{key}.");
        }

        var ownName = MailNames.MessageSegment(message.It, await ZoneAsync(ct), message.Place.HoldsOwn);
        // Its name alone without its key is no folder's either: that is a message renamed, or its key forgotten.
        var folder = under is [.. var above, var last]
                     && (MailNames.NumberIn(last) is not null || last == ownName[..^key.Length].TrimEnd()) ? above : under;
        var (there, found) = (await TreeAsync(message.Of, ct)).Locate(folder);
        // What is made for it is the folders on the way to its name: a last name there is none of may be one meant for it.
        if (folder.Length == 0 || folder.Length == under.Length && found < folder.Length
            || under.Length > folder.Length && MailNames.NumberIn(under[^1]) is { } number && number != message.It.Number)
        {
            var folders = $"{MountPoint}/{message.Of.Directory}/{FoldersName}";
            return Fail<Landing>(ToolError.Codes.NotFound,
                $"There is no mail folder at {FileSystemResolution.ToVirtualPath(MountPoint, path)}, and a message keeps its own name wherever it goes.",
                $"To move it, name the folder and its key: {folders}/{there?.Path ?? "<folder>"}/{key}. A folder on the way that is not there is made. "
                + FoldersOf(await TreeAsync(message.Of, ct)));
        }

        return await LandingAsync(message.Of, folder, mayMake, ct);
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
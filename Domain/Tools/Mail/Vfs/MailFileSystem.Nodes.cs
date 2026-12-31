using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Vfs;

// What a path names.
public sealed partial class MailFileSystem
{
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
                [var name] when Actions.Any(action => action.Name == name) => Found(new MailNode.Action(mailbox, name)),
                [MailNames.OperationsName] => Found(new MailNode.Operations(mailbox)),
                [MailNames.OperationsName, var name] => await OperationAtAsync(mailbox, path!, name, ct),
                [RulesName, ..] when !rules.AreKept(_reader, mailbox) => HasNoRules<MailNode>(mailbox),
                [RulesName] => Found(new MailNode.Rules(mailbox)),
                [RulesName, var name] => await RuleAtAsync(mailbox, path!, name, ct),
                [ContactsName, ..] when !contacts.AreKept(_reader, mailbox) => HasNoContacts<MailNode>(mailbox),
                [ContactsName] => Found(new MailNode.Contacts(mailbox)),
                [ContactsName, var name] => await ContactAtAsync(mailbox, path!, name, ct),
                [DraftsName] => Found(new MailNode.Drafts(mailbox)),
                [DraftsName, var name, .. var within] => await DraftNamedAsync(mailbox, name, ct) is { } draft
                    ? await InAMessageAsync(draft, path!, within, ct)
                    : NotFound<MailNode>(path!),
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

        if (MailNames.NumberIn(segments[named]) is not { } number)
        {
            return NotFound<MailNode>(path);
        }

        var message = await index.MessageAsync(_reader!, mailbox.Id, number, ct);
        return message switch
        {
            null => NotFound<MailNode>(path),
            { FolderId: { } folder } when place is not null && folder == place.Folder.Id =>
                await InAMessageAsync(new MailNode.Message(mailbox, place, message), path, segments[(named + 1)..], ct),
            { FolderId: { } folder } when tree.Folders.FirstOrDefault(p => p.Folder.Id == folder) is { } elsewhere =>
                Fail<MailNode>(ToolError.Codes.NotFound, $"Path not found: {path}",
                    $"{MailNames.KeyOf(number)} is now at {MountPoint}/{PathOf(mailbox, elsewhere, message, await ZoneAsync(ct))}."),
            _ => Fail<MailNode>(ToolError.Codes.NotFound, $"Path not found: {path}",
                $"{MailNames.KeyOf(number)} is no longer in the mailbox.")
        };
    }

    private async Task<FsResult<MailNode>> InAMessageAsync(
        MailNode.Message message, string path, string[] within, CancellationToken ct)
    {
        switch (within)
        {
            case []:
                return Found(message);
            case [var name] when TextsOf(message).Contains(name):
                return Found(new MailNode.MessageFile(message, name));
            case [MailNode.Send.Name] when message.Written is not null:
                return Found(new MailNode.Send(message));
            // Outlook does not mark a message that has only pictures shown in its text.
            case [MailNode.Attachments.Name] when message.It.HasAttachments || message.Written is not null:
                return Found(new MailNode.Attachments(message));
            case [MailNode.Attachments.Name] or [MailNode.Attachments.Name, _]:
                if (!(await AttachedAsync(message, ct)).TryGetValue(out var attached, out var failed))
                {
                    return new FsResult<MailNode>.Err(failed);
                }

                return within is [_, var asked]
                    ? attached.FirstOrDefault(file => file.Name.Equals(asked.Normalize(), StringComparison.OrdinalIgnoreCase)) is { } file
                        ? Found(new MailNode.Attachment(message, file))
                        : NotFound<MailNode>(path)
                    : attached.Count > 0 ? Found(new MailNode.Attachments(message)) : NotFound<MailNode>(path);
            default:
                return NotFound<MailNode>(path);
        }
    }

    private async Task<FsResult<MailNode>> OperationAtAsync(IndexedMailbox mailbox, string path, string name, CancellationToken ct) =>
        name.EndsWith(OperationEnding, StringComparison.OrdinalIgnoreCase)
        && MailNames.OperationIn(name[..^OperationEnding.Length]) is { } number
        && (await filing.OperationsAsync(_reader!, mailbox.Id, ct)).FirstOrDefault(operation => operation.Number == number) is { } it
            ? Found(new MailNode.Operation(mailbox, it))
            : NotFound<MailNode>(path);

    // The message a node is, or is part of.
    private static MailNode.Message? MessageOf(MailNode node) => node switch
    {
        MailNode.Message message => message,
        MailNode.Attachments attachments => attachments.Holding,
        MailNode.InAMessage file => file.Holding,
        MailNode.Send send => send.Holding,
        _ => null
    };

    private static FsResult<MailNode> Found(MailNode node) => new FsResult<MailNode>.Ok(node);
}
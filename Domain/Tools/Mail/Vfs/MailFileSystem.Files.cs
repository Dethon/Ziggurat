using System.Text;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using Domain.DTOs.Tables;
using Domain.Tools.FileSystem;
using Domain.Tools.Mail.Reading;

namespace Domain.Tools.Mail.Vfs;

// What a message's directory holds, which its provider is asked for.
public sealed partial class MailFileSystem
{
    // `directory`: the message's own, as it was asked for. Its provider is asked for the names of what came attached only
    // where one could match.
    private async Task<FsResult<FsGlobResult>> InAMessageAsync(
        MailNode.Message message, string directory, (string Base, string Pattern) asked, GlobScope scope, CancellationToken ct)
    {
        IReadOnlyList<AttachedFile>? attached = null;
        if (!scope.DirsOnly && GlobReach.Of(asked.Base, asked.Pattern)($"{directory}/{MailNode.Attachments.Name}")
            && !(await AttachedAsync(message, ct)).TryGetValue(out attached, out var failed))
        {
            return new FsResult<FsGlobResult>.Err(failed);
        }

        return GlobRegex.Guarded(asked.Pattern, () =>
        {
            IReadOnlyList<string> entries =
            [
                .. HeldBy(directory, FilesIn(message),
                    message.Written is not null || (attached is null ? message.It.HasAttachments : attached.Count > 0), scope),
                .. (attached ?? []).Select(file => $"{directory}/{MailNode.Attachments.Name}/{file.Name}").Where(scope.Matches).Select(path => $"/{path}")
            ];
            return new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = entries, Truncated = false, Total = entries.Count,
                Executables = message.Written is not null && entries.Contains($"/{directory}/{MailNode.Send.Name}") ? [$"/{directory}/{MailNode.Send.Name}"] : null
            });
        });
    }

    // What is directly in a message's directory.
    private static IEnumerable<string> HeldBy(string directory, IReadOnlyList<string> texts, bool hasAttachments, GlobScope scope) =>
    [
        .. scope.DirsOnly ? [] : texts.Select(name => $"{directory}/{name}").Where(scope.Matches).Select(path => $"/{path}"),
        .. hasAttachments && $"{directory}/{MailNode.Attachments.Name}" is var attachments && scope.Matches(attachments) ? [$"/{attachments}/"] : Array.Empty<string>()
    ];

    // Whether a pattern from above the messages asks for files they came with, and not for the messages' own.
    private static bool CouldNameAnAttachment(string pattern, string last) =>
        pattern.Contains($"{MailNode.Attachments.Name}/", StringComparison.Ordinal)
        || pattern.Contains("**", StringComparison.Ordinal)
        && !GlobBraceExpander.Expand(last).Any(name => _messageFiles.Append(MailNode.Attachments.Name).Any(GlobRegex.CompileMatcher(name)));

    // What came attached to a message, or why it cannot be told now.
    private Task<FsResult<IReadOnlyList<AttachedFile>>> AttachedAsync(MailNode.Message message, CancellationToken ct) =>
        AskedAsync(message.Of, $"What came with {MailNames.KeyOf(message.It.Number)} could not be asked just now.", async () =>
            await reader.AttachedAsync(_reader!, message.Of, message.It, ct) is { } attached
                ? new FsResult<IReadOnlyList<AttachedFile>>.Ok(attached)
                : Gone<IReadOnlyList<AttachedFile>>(message.It));

    // Why a file that came attached is not opened here at all.
    private static ToolErrorResult? Unservable(MailNode.Attachment attachment)
    {
        const string hint = "Its person opens it from the message in Outlook.";
        return attachment.File.It switch
        {
            { Kind: MailAttachmentKind.Link } => new ToolErrorResult
            {
                ErrorCode = ToolError.Codes.UnsupportedOperation, Hint = hint,
                Message = $"{attachment.Within} is only a link to a file kept somewhere else, which cannot be opened here."
            },
            { Size: > MostFileBytes and var size } => new ToolErrorResult
            {
                ErrorCode = ToolError.Codes.InvalidArgument, Hint = hint,
                Message = $"{attachment.Within} is about {MailPages.SizeOf(size)}, and no file over {MailPages.SizeOf(MostFileBytes)} is opened here."
            },
            _ => null
        };
    }

    private async Task<FsResult<byte[]>> WrittenAsync(MailNode.InAMessage file, CancellationToken ct) =>
        (await HeldAsync(file, (key, render) => snapshots.PeekAsync(key, render, ct), ct)).TryGetValue(out var held, out var failed)
            ? new FsResult<byte[]>.Ok(held.Bytes ?? [])
            : new FsResult<byte[]>.Err(failed);

    // A file of a message, kept in memory for as long as a read of it lasts, or why it cannot be read now.
    private async Task<FsResult<HeldBytes>> HeldAsync(
        MailNode.InAMessage file, Func<string, Func<CancellationToken, Task<byte[]?>>, Task<HeldBytes>> hold, CancellationToken ct)
    {
        if (file is MailNode.Attachment attachment && Unservable(attachment) is { } refusal)
        {
            return new FsResult<HeldBytes>.Err(refusal);
        }

        var (mailbox, _, message) = file.Holding;
        var zone = await ZoneAsync(ct);
        return await AskedAsync(mailbox,
            $"What {MailNames.KeyOf(message.Number)} holds could not be fetched for {MountPoint}/{mailbox.Directory} just now. Who it is from, "
            + "its subject and how it begins are in `messages`.",
            // What is written over a moment after it was read is another file.
            async () => await hold(
                            $"{KeyOf(mailbox, zone)}/{message.Number}/{file.Within}/"
                            + $"{(file as MailNode.Attachment)?.File.It.Id ?? file.Holding.Written?.Written}",
                            c => FileAsync(file, zone, c)) is var held
                        && held is { Bytes: null, Lost: false }
                ? Gone<HeldBytes>(message)
                : new FsResult<HeldBytes>.Ok(held));
    }

    // What whoever keeps a mailbox is asked, or why it cannot answer: `away`, for as long as it lasts.
    private async Task<FsResult<T>> AskedAsync<T>(IndexedMailbox mailbox, string away, Func<Task<FsResult<T>>> ask) where T : class
    {
        try
        {
            return await ask();
        }
        catch (MailUnavailableException)
        {
            return Fail<T>(ToolError.Codes.TransientDependency, away);
        }
        catch (Exception ex) when (ex is MailboxRefusedException or NoMailboxException)
        {
            return Fail<T>(ToolError.Codes.Authentication,
                $"The sign-in of {MountPoint}/{mailbox.Directory} has ended, so no message of it can be opened or searched.", WhereToLink);
        }
    }

    private static FsResult<T> Gone<T>(IndexedMessage message) where T : class =>
        Fail<T>(ToolError.Codes.NotFound, message.IsDraft
            ? $"{MailNames.KeyOf(message.Number)} is a draft no more: it was sent, or thrown away."
            : $"{MailNames.KeyOf(message.Number)} is no longer in the mailbox.");

    private async Task<byte[]?> FileAsync(MailNode.InAMessage file, TimeZoneInfo zone, CancellationToken ct)
    {
        var (mailbox, _, message) = file.Holding;
        if (file is MailNode.Attachment { File: var attached })
        {
            return await reader.FileAsync(_reader!, mailbox, message, attached, zone, ct);
        }

        if (file.Holding.Written is { } draft)
        {
            return (await drafts.ReadAsync(_reader!, mailbox, draft, ct)).File is { } written ? _utf8.GetBytes(written.Write()) : null;
        }

        var pathOf = PathsIn(mailbox, await TreeAsync(mailbox, ct), zone);
        if (file.Within == ThreadName)
        {
            return _utf8.GetBytes(MailPages.Thread(await reader.ThreadAsync(_reader!, mailbox, message, ct), pathOf, zone));
        }

        return await reader.MessagesAsync(_reader!, mailbox, [message], ct) is [var read]
            ? _utf8.GetBytes(file.Within == LinksName ? MailPages.Links(read) : MailPages.Message(read, pathOf, zone))
            : null;
    }

    // Where each message of a mailbox is, whole; nothing for one that is in no folder of it.
    private Func<IndexedMessage, string> PathsIn(IndexedMailbox mailbox, MailTree tree, TimeZoneInfo zone)
    {
        var places = tree.Folders.ToDictionary(place => place.Folder.Id);
        return message => message.FolderId is { } folder && places.TryGetValue(folder, out var place)
            ? $"{MountPoint}/{PathOf(mailbox, place, message, zone)}"
            : "";
    }

    private FsResult<FsBlobReadResult> PartOf(HeldBytes held, string path, long offset, int length) => held.Lost
        ? Fail<FsBlobReadResult>(ToolError.Codes.TransientDependency,
            $"'{path}' was rendered again since this read began, so its next bytes would be from another "
            + "version of the file: read it again from the start.")
        : RangeOf(held.Bytes ?? [], offset, length);
}
using System.Security.Cryptography;
using System.Text;
using Domain.DTOs.Mail;
using Domain.DTOs.Tables;
using Domain.Tools.Mail.Contacts;
using Domain.Tools.Mail.Rules;

namespace Domain.Tools.Mail;

// The index as the tables a statement sees and a script reads, and what each column means, which the README is written from.
public static class MailTables
{
    public const string MessagesName = "messages";
    public const string FoldersName = "folders";
    public const string RulesName = "rules";
    public const string ContactsName = "contacts";

    public static IReadOnlyList<(TableColumn Column, string Means)> MessageColumns { get; } =
    [
        (new("mailbox", ColumnType.Text), "the mailbox's directory under `/mail`"),
        (new("key", ColumnType.Text), "the message's own key, `~k3f9`: the same wherever it is moved"),
        (new("path", ColumnType.Text), "its directory, ready for the file tools"),
        (new("folder", ColumnType.Text), "the folder it is in, as under `folders/`: `Inbox`, `Facturas/2026`"),
        (new("folder_role", ColumnType.Text),
            "which of the mailbox's own that is, whatever language its name is in: `inbox`, `drafts`, `sent`, `archive`, `junk`, `deleted` or `outbox`; empty for one the person made"),
        (new("received", ColumnType.Instant), "when it arrived, or was sent"),
        (new("from_name", ColumnType.Text), "the sender's name, as they give it: anybody may write any name"),
        (new("from_address", ColumnType.Text), "the sender's address, in lower case"),
        (new("from_domain", ColumnType.Text), "what follows its `@`"),
        (new("to_addresses", ColumnType.Text), "whom it is to, `name <address>`, separated by commas"),
        (new("cc_addresses", ColumnType.Text), "whom it is copied to, the same way"),
        (new("subject", ColumnType.Text), "its subject"),
        (new("preview", ColumnType.Text), "how its text begins, up to 255 characters"),
        (new("thread", ColumnType.Text), "the same for every message of one conversation"),
        (new("is_read", ColumnType.Boolean), "whether it is marked read"),
        (new("is_flagged", ColumnType.Boolean), "whether it is flagged"),
        (new("is_draft", ColumnType.Boolean), "whether it is a draft, never sent"),
        (new("has_attachments", ColumnType.Boolean), "whether files came with it; a picture its text shows is not counted"),
        (new("importance", ColumnType.Text), "`low`, `normal` or `high`, as its sender set it"),
        (new("categories", ColumnType.Text), "the categories it is in, separated by commas")
    ];

    public static IReadOnlyList<(TableColumn Column, string Means)> FolderColumns { get; } =
    [
        (new("mailbox", ColumnType.Text), "the mailbox's directory under `/mail`"),
        (new("folder", ColumnType.Text), "its path under `folders/`, as in `messages`"),
        (new("path", ColumnType.Text), "its directory"),
        (new("role", ColumnType.Text), "as `folder_role` in `messages`"),
        (new("messages", ColumnType.Integer), "how many messages it holds itself"),
        (new("unread", ColumnType.Integer), "how many of them are not marked read"),
        (new("is_copied", ColumnType.Boolean), "false while its older messages are still being copied here")
    ];

    public static IReadOnlyList<(TableColumn Column, string Means)> ContactColumns { get; } =
    [
        (new("mailbox", ColumnType.Text), "the mailbox's directory under `/mail`"),
        (new("key", ColumnType.Text), "what names the contact, as `~c41f`"),
        (new("path", ColumnType.Text), "its file"),
        .. ContactParts.All.Select(kind => (new TableColumn(kind.Name, kind.Column), kind.Says + (kind.Takes switch
        {
            ContactValue.Several or ContactValue.Emails => ", joined by `; `",
            ContactValue.Address => ", in one line",
            _ => ""
        })))
    ];

    public static IReadOnlyList<(TableColumn Column, string Means)> RuleColumns { get; } =
    [
        (new("mailbox", ColumnType.Text), "the mailbox's directory under `/mail`"),
        (new("name", ColumnType.Text), "its name"),
        (new("path", ColumnType.Text), "its file, which holds it as it is written"),
        (new("position", ColumnType.Integer), "its `order`: they run from the lowest on"),
        (new("is_on", ColumnType.Boolean), "whether it runs"),
        (new("applies_when", ColumnType.Text), "which messages it runs on, in words"),
        (new("unless", ColumnType.Text), "which of those it leaves, in words; empty for none"),
        (new("does", ColumnType.Text), "what it does with one, in words"),
        (new("in_error", ColumnType.Boolean), "whether Outlook marks it as in error, and does not run it"),
        (new("is_read_only", ColumnType.Boolean), "whether Outlook keeps it from being changed here")
    ];

    public static Table Messages(IEnumerable<MailboxContents> mailboxes, string mountPoint, TimeZoneInfo zone) =>
        new(MessagesName, [.. MessageColumns.Select(c => c.Column)],
        [
            .. from contents in mailboxes
            let places = contents.Tree.Folders.ToDictionary(place => place.Folder.Id)
            from message in contents.Messages
            where message.FolderId is { } folder && places.ContainsKey(folder)
            let place = places[message.FolderId!.Value]
            select (IReadOnlyList<object?>)
            [
                contents.Mailbox.Directory, MailNames.KeyOf(message.Number),
                $"{mountPoint}/{contents.Mailbox.Directory}/folders/{place.Path}/{MailNames.MessageSegment(message, zone, place.HoldsOwn)}",
                place.Path, RoleOf(place.Folder), TimeZoneInfo.ConvertTime(message.ReceivedAt, zone), message.FromName, message.FromAddress,
                message.FromAddress[(message.FromAddress.LastIndexOf('@') + 1)..], message.To, message.Cc, message.Subject, message.Preview,
                ThreadOf(message.ThreadId), message.IsRead, message.IsFlagged, message.IsDraft, message.HasAttachments,
                message.Importance.ToString().ToLowerInvariant(), message.Categories
            ]
        ]);

    public static Table Folders(IEnumerable<MailboxContents> mailboxes, string mountPoint) =>
        new(FoldersName, [.. FolderColumns.Select(c => c.Column)],
        [
            .. from contents in mailboxes
            let messages = contents.Messages.ToLookup(message => message.FolderId)
            from place in contents.Tree.Folders
            select (IReadOnlyList<object?>)
            [
                contents.Mailbox.Directory, place.Path, $"{mountPoint}/{contents.Mailbox.Directory}/folders/{place.Path}",
                RoleOf(place.Folder), messages[place.Folder.Id].Count(),
                messages[place.Folder.Id].Count(message => !message.IsRead), place.Folder.IsCopied
            ]
        ]);

    public static Table Contacts(IEnumerable<ContactRow> contacts, string mountPoint) =>
        new(ContactsName, [.. ContactColumns.Select(c => c.Column)],
        [
            .. contacts.Select(row => (IReadOnlyList<object?>)
            [
                row.Directory, MailNames.ContactKeyOf(row.Contact.Number), $"{mountPoint}/{row.Path}",
                .. ContactParts.All.Select(kind => ContactParts.Cell(kind, row.Contact.It))
            ])
        ]);

    public static Table Rules(IEnumerable<RuleRow> rules, string mountPoint) =>
        new(RulesName, [.. RuleColumns.Select(c => c.Column)],
        [
            .. rules.Select(row => (IReadOnlyList<object?>)
            [
                row.Directory, row.It.Name, $"{mountPoint}/{row.Directory}/{MailNames.RulesName}/{row.File}", row.It.Order, row.It.IsOn,
                row.Words.When, row.Words.Unless, row.Words.Does, row.It.IsInError, row.It.IsReadOnly
            ])
        ]);

    private static string? RoleOf(IndexedFolder folder) => folder.Role?.ToString().ToLowerInvariant();

    // A provider's own name for a conversation runs past a hundred characters, which every answer would pay for.
    private static string ThreadOf(string threadId) =>
        threadId.Length == 0 ? "" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(threadId)).AsSpan(0, 6));
}

// Path: under the mount.
public sealed record ContactRow(string Directory, string Path, IndexedContact Contact)
{
    public override string ToString() => nameof(ContactRow);
}

// File: its name under rules/.
public sealed record RuleRow(string Directory, string File, MailRule It, RuleWords Words)
{
    public override string ToString() => nameof(RuleRow);
}

public sealed record MailboxContents(IndexedMailbox Mailbox, MailTree Tree, IReadOnlyList<IndexedMessage> Messages);
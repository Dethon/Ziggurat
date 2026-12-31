using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// A folder as its provider has it. ParentId names no folder of the list for one at the top.
[PublicAPI]
public sealed record MailFolder(string Id, string? ParentId, string Name, MailFolderRole? Role = null);

// What one of the mailbox's own folders is, whatever language its name is in; null for a folder the person made.
public enum MailFolderRole
{
    Inbox,
    Drafts,
    Sent,
    Archive,
    Junk,
    Deleted,
    Outbox
}
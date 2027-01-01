using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// A linked mailbox as the mail server keeps it. Directory is its place under /mail, the same for as long as it is linked.
// BegunAt is when its first copy began, null while nothing of it is known. RefreshedAt is when it was last as it is here,
// null until that copy is whole.
[PublicAPI]
public sealed record IndexedMailbox(string Id, string Directory, string Provider, string Address)
{
    public DateTimeOffset? BegunAt { get; init; }
    public DateTimeOffset? RefreshedAt { get; init; }
    public bool Ended { get; init; }

    public override string ToString() => $"{nameof(IndexedMailbox)} {{ Id = {Id}, Provider = {Provider} }}";
}

// CopiedBackTo is the oldest message its first copy has reached, null before its first page; IsCopied, that it reached
// the end.
[PublicAPI]
public sealed record IndexedFolder(
    int Id, string ProviderId, string? ParentId, string Name, MailFolderRole? Role, bool IsCopied, DateTimeOffset? CopiedBackTo)
{
    public bool IsOwn { get; init; } = Role is not null;

    public override string ToString() => $"{nameof(IndexedFolder)} {{ Id = {Id} }}";
}

// Number is the message's own in its mailbox, never another's afterwards: its key is written from it (MailNames). FolderId
// is null for a message that is no longer in the mailbox. To and Cc are written as a reader sees them. Subject and Preview
// have been judged (MailSecrets) already.
[PublicAPI]
public sealed record IndexedMessage
{
    public required int Number { get; init; }
    public required string ProviderId { get; init; }
    public required int? FolderId { get; init; }
    public required string ThreadId { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
    public required string FromName { get; init; }
    public required string FromAddress { get; init; }
    public required string To { get; init; }
    public required string Cc { get; init; }
    public required string Subject { get; init; }
    public required bool IsRead { get; init; }
    public required bool IsFlagged { get; init; }
    public required bool IsDraft { get; init; }
    public required bool HasAttachments { get; init; }
    public required MailImportance Importance { get; init; }
    public required string Categories { get; init; }
    public required string Preview { get; init; }

    public override string ToString() => $"{nameof(IndexedMessage)} {{ Number = {Number} }}";
}

// Why what is kept of a mailbox is not as the mailbox is now.
public enum MailTrouble
{
    // It could not be asked, or not in the time a question waits.
    Behind,

    // The account that was linked has none.
    NoMailbox
}
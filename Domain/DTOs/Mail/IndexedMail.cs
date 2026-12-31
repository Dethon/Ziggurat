using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// A linked mailbox as the mail server keeps it. Directory is its place under /mail, the same for as long as it is linked.
// FoldersAt is when its folders were last listed, null before the first time.
[PublicAPI]
public sealed record IndexedMailbox(
    string Id, string Directory, string Provider, string Address, DateTimeOffset? FoldersAt = null, bool Ended = false)
{
    public override string ToString() => $"{nameof(IndexedMailbox)} {{ Id = {Id}, Provider = {Provider} }}";
}

// CopiedBackTo is the oldest message its first copy has reached, null before its first page; IsCopied, that it reached
// the end.
[PublicAPI]
public sealed record IndexedFolder(
    int Id, string ProviderId, string? ParentId, string Name, MailFolderRole? Role, bool IsCopied, DateTimeOffset? CopiedBackTo)
{
    public override string ToString() => $"{nameof(IndexedFolder)} {{ Id = {Id} }}";
}

// Number is the message's own in its mailbox, never another's afterwards: its key is written from it (MailNames). FolderId
// is null for a message that is no longer in the mailbox. To and Cc are written as a reader sees them.
[PublicAPI]
public sealed record IndexedMessage
{
    public required int Number { get; init; }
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

    public override string ToString() => $"{nameof(IndexedMessage)} {{ Number = {Number} }}";
}
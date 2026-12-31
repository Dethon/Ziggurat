using Domain.DTOs.Mail;

namespace McpServerMail.Store;

// A mailbox its person linked. LinkId is the accounts service's own id of the link: linked anew after an unlinking, it is
// another mailbox here.
public sealed class Mailbox
{
    public int Id { get; set; }
    public required string LinkId { get; init; }
    public required string TenantId { get; init; }
    public required string UserId { get; init; }
    public required string Provider { get; init; }
    public required string Address { get; set; }

    // Its place under /mail, never changed while it is linked, so a path the person was told goes on working.
    public required string Directory { get; init; }

    // Its provider ended the sign-in, or its person is disabled or their household suspended: nothing is asked for it, and
    // nothing kept of it is deleted.
    public bool Ended { get; set; }
    public bool Stopped { get; set; }

    // When its first copy began, and when it was last as it is here: null while nothing is known of it, and until that copy
    // is whole.
    public DateTimeOffset? BegunAt { get; set; }
    public DateTimeOffset? RefreshedAt { get; set; }

    // When its contacts were last as they are here; null until they are first asked about.
    public DateTimeOffset? ContactsReadAt { get; set; }

    // The last number a message, a contact or an operation of it was given. It only grows, so a key never comes to name another.
    public int LastNumber { get; set; }
}

public sealed class Folder
{
    public int Id { get; set; }
    public int MailboxId { get; init; }
    public Mailbox Mailbox { get; init; } = null!;
    public required string ProviderId { get; init; }
    public string? ParentId { get; set; }
    public required string Name { get; set; }
    public MailFolderRole? Role { get; set; }
    public bool IsOwn { get; set; }

    // Where the provider's changes to it are read on from; null before its first page.
    public string? Cursor { get; set; }
    public bool IsCopied { get; set; }
    public DateTimeOffset? CopiedBackTo { get; set; }

    // Its cursor was lost and it is being read again from its start: a message it does not come to (IsDoubted) left
    // meanwhile.
    public bool IsReadAgain { get; set; }
}

public sealed class Message
{
    public int MailboxId { get; init; }
    public Mailbox Mailbox { get; init; } = null!;
    public int Number { get; init; }
    public required string ProviderId { get; init; }

    // Null once it left the mailbox. The row stays for a while (LeftAt), since a move is told as leaving one folder and
    // arriving in another, in either order, and its key has to outlive that.
    public int? FolderId { get; set; }
    public Folder? Folder { get; init; }
    public DateTimeOffset? LeftAt { get; set; }
    public bool IsDoubted { get; set; }

    public string ThreadId { get; set; } = "";
    public DateTimeOffset ReceivedAt { get; set; }
    public string FromName { get; set; } = "";
    public string FromAddress { get; set; } = "";
    public string To { get; set; } = "";
    public string Cc { get; set; } = "";
    public string Subject { get; set; } = "";
    public bool IsRead { get; set; }
    public bool IsFlagged { get; set; }
    public bool IsDraft { get; set; }
    public bool HasAttachments { get; set; }
    public MailImportance Importance { get; set; } = MailImportance.Normal;
    public string Categories { get; set; } = "";
    public string Preview { get; set; } = "";
}

// A draft begun here, by the name it was given. Its text is in the mailbox alone.
public sealed class Draft
{
    public int MailboxId { get; init; }
    public int Number { get; init; }
    public Message Message { get; init; } = null!;
    public required string Name { get; init; }

    // The number of the message it replies to, which it may outlive.
    public int? Answers { get; init; }

    // KeptDraft.Written.
    public required string Written { get; set; }

    // KeptDraft.TriedAt.
    public DateTimeOffset? TriedAt { get; set; }
}

// One of the mailbox's contacts.
public sealed class Contact
{
    public int MailboxId { get; init; }
    public Mailbox Mailbox { get; init; } = null!;
    public int Number { get; init; }

    // Another once it was removed and made again.
    public required string ProviderId { get; set; }

    // All of it, as its file holds it (ContactFile).
    public string Text { get; set; } = "";

    // The row stays for a while, so that one put back is found by the key it had.
    public DateTimeOffset? LeftAt { get; set; }
}

// Changes made here as one: what was where, kept for a while so that it can be put back.
public sealed class Operation
{
    public int MailboxId { get; init; }
    public Mailbox Mailbox { get; init; } = null!;
    public int Number { get; init; }
    public required string What { get; init; }
    public DateTimeOffset StartedAt { get; init; }

    // When its provider was last asked for any of it.
    public DateTimeOffset? AskedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public MailStop? StoppedBy { get; set; }
    public List<OperationStep> Steps { get; init; } = [];
}

// MailStep, as it is kept, in its place among the others. It outlives the message and the folders it names.
public sealed class OperationStep
{
    public int MailboxId { get; set; }
    public int OperationNumber { get; set; }
    public Operation Operation { get; init; } = null!;
    public int Place { get; init; }

    // Of a contact that is made, 0 until it is.
    public int Number { get; set; }
    public MailAspect Of { get; init; }
    public int Was { get; init; }
    public int Becomes { get; init; }

    // MailRenaming, or ContactChange.
    public string? TextWas { get; init; }
    public string? TextBecomes { get; set; }
    public MailStepState State { get; set; }
}
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Domain.Contracts;

// One linked mailbox at whoever keeps it (Outlook, and later others). What cannot be asked is a
// MailUnavailableException, a sign-in that no longer opens it a MailboxRefusedException, and an account that has no
// mailbox a NoMailboxException. How it is called is the provider's own affair: how much at once, and how soon again.
// Every provider answers the one suite, MailProviderContract.
public interface IMailProvider
{
    // Every folder at any depth, as they are now.
    Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct);

    // The next page of each of these folders, in the order they are asked in. An id is the same after a move.
    Task<IReadOnlyList<FolderAnswer>> ChangesAsync(IReadOnlyList<FolderCursor> asked, CancellationToken ct);

    // What each of these messages says, in the order they are asked in; null for one that is not there any more. A message
    // read is not marked read.
    Task<IReadOnlyList<MailBody?>> BodiesAsync(IReadOnlyList<string> ids, CancellationToken ct);

    // What came attached to a message, in an order that stays; null where the message is not there any more.
    Task<IReadOnlyList<MailAttachment>?> AttachmentsAsync(string id, CancellationToken ct);

    // Null where it is not there any more, or is only a link.
    Task<AttachmentContent?> OpenAsync(string id, MailAttachment attachment, CancellationToken ct);

    // The messages that hold every one of these words, in what they say of themselves, their text or what came attached;
    // in these folders alone, each for itself, or in the whole mailbox where none is named.
    Task<MailFound> SearchAsync(IReadOnlyList<string> words, IReadOnlyList<string> folders, CancellationToken ct);

    // Makes these changes, and says of each what came of it, in the order they are asked in. Where it throws, any of them
    // may have been made.
    Task<IReadOnlyList<MailChanged>> ChangeAsync(IReadOnlyList<MailChange> changes, CancellationToken ct);

    // A folder made in another, or at the top. Null where it is refused: the name is taken there, or is no name for one.
    // Where it throws, it may have been made.
    Task<MailFolder?> MakeFolderAsync(string? parentId, string name, CancellationToken ct);

    // The most bytes a file attached to a draft may have.
    long MostFileBytes { get; }

    // A draft of its own, among the mailbox's. Where it throws, it may have been made.
    Task<DraftAnswer> MakeDraftAsync(DraftParts parts, CancellationToken ct);

    // One that answers a message, or everybody it went to, as its provider begins it: to whom, with what subject, and what
    // it quotes. Gone where the message is. Where it throws, it may have been made.
    Task<DraftAnswer> AnswerAsync(string id, bool toAll, CancellationToken ct);

    // As it is now. Gone where it is a draft no more.
    Task<DraftAnswer> DraftAsync(string id, CancellationToken ct);

    // Written over only while it is still that version of it.
    Task<DraftAnswer> ChangeDraftAsync(string id, string version, DraftParts parts, CancellationToken ct);

    Task<ChangeEnd> AttachAsync(string id, DraftAttachment file, CancellationToken ct);

    Task<ChangeEnd> DetachAsync(string id, string attachmentId, CancellationToken ct);

    // Sent as it is now, and asked for once: tried again only where its provider said that it did not. Where it throws, it
    // may have gone.
    Task<DraftSending> SendAsync(string id, CancellationToken ct);

    // Null for a provider that has none.
    IMailRules? Rules { get; }

    IMailContacts? Contacts { get; }
}

public interface IMailProviders
{
    IMailProvider Open(LinkedMailbox mailbox);

    IMailProvider Open(Account owner, IndexedMailbox mailbox) =>
        Open(new LinkedMailbox(mailbox.Id, owner.TenantId, owner.UserId, mailbox.Provider, mailbox.Address));
}

// The mailboxes people linked and the way into each, kept by the accounts service.
public interface ILinkedMailboxes
{
    Task<IReadOnlyList<LinkedMailbox>> AllAsync(CancellationToken ct);

    Task<MailboxAccess> AccessAsync(MailboxAccessQuery query, CancellationToken ct);
}

// The provider could not be asked. It passes.
public sealed class MailUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class NoMailboxException() : Exception("the account has no mailbox");

public sealed class MailboxRefusedException(MailboxRefusal reason) : Exception($"the mailbox does not open: {reason}")
{
    public MailboxRefusal Reason { get; } = reason;
}
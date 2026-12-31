using Domain.DTOs.Mail;

namespace Domain.Contracts;

// One linked mailbox at whoever keeps it (Outlook, and later others). What cannot be asked is a
// MailUnavailableException, and a sign-in that no longer opens it a MailboxRefusedException. Every provider answers
// the one suite, MailProviderContract.
public interface IMailProvider
{
    // Every folder at any depth, as they are now.
    Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct);

    // One page of a folder's messages, from the cursor the last page answered or from its start. An id is the same after a
    // move. A cursor the provider no longer knows is a MailCursorLostException: begin again without one. A folder that is
    // not there any more is a MailFolderGoneException.
    Task<MailChanges> ChangesAsync(string folderId, string? cursor, CancellationToken ct);
}

public interface IMailProviders
{
    IMailProvider Open(LinkedMailbox mailbox);
}

// The mailboxes people linked and the way into each, kept by the accounts service.
public interface ILinkedMailboxes
{
    Task<IReadOnlyList<LinkedMailbox>> AllAsync(CancellationToken ct);

    Task<MailboxAccess> AccessAsync(MailboxAccessQuery query, CancellationToken ct);
}

// The provider could not be asked, or asked to be left alone for a while (RetryAfter). It passes.
public sealed class MailUnavailableException(string message, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed class MailCursorLostException() : Exception("the provider no longer knows this cursor");

public sealed class MailFolderGoneException() : Exception("the folder is not there any more");

public sealed class MailboxRefusedException(MailboxRefusal reason) : Exception($"the mailbox does not open: {reason}")
{
    public MailboxRefusal Reason { get; } = reason;
}
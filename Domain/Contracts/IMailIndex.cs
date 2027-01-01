using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Domain.Contracts;

// What is kept of each linked mailbox: its folders and one row per message, never a body. Every question names whose, and
// another person's mailbox answers as one that is not there.
public interface IMailIndex
{
    Task<IReadOnlyList<IndexedMailbox>> MailboxesAsync(Account owner, CancellationToken ct);

    Task<IReadOnlyList<IndexedFolder>> FoldersAsync(Account owner, string mailboxId, CancellationToken ct);

    // Newest first, every message in these folders.
    Task<IReadOnlyList<IndexedMessage>> MessagesAsync(
        Account owner, string mailboxId, IReadOnlyCollection<int> folders, CancellationToken ct);

    // One that left the mailbox included.
    Task<IndexedMessage?> MessageAsync(Account owner, string mailboxId, int number, CancellationToken ct);

    // Those of these messages, by their numbers, one that left the mailbox included.
    Task<IReadOnlyList<IndexedMessage>> NumberedAsync(
        Account owner, string mailboxId, IReadOnlyCollection<int> numbers, CancellationToken ct);

    // Those of these messages, by their provider's ids, that are in the mailbox, newest first.
    Task<IReadOnlyList<IndexedMessage>> FindAsync(
        Account owner, string mailboxId, IReadOnlyCollection<string> providerIds, CancellationToken ct);

    // A conversation oldest first, in whatever folders it is: what was sent and received of it, no draft.
    Task<IReadOnlyList<IndexedMessage>> ThreadAsync(Account owner, string mailboxId, string threadId, CancellationToken ct);
}

// Asked before the index is read: brings the person's mailboxes up to what is linked now, and what they hold up to now.
public interface IMailUpkeep
{
    // Those of theirs it could not bring up to now, by their id, and why. Never throws for a provider or an accounts
    // service that is away: what is kept answers.
    Task<IReadOnlyDictionary<string, MailTrouble>> FreshenAsync(Account owner, CancellationToken ct);
}
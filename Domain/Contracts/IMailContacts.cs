using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Domain.Contracts;

// The contacts of one mailbox, at a provider that has any. Throws as IMailProvider does; where a change throws, it may have
// been made.
public interface IMailContacts
{
    // Every one of them, in whatever folder of contacts it is.
    Task<IReadOnlyList<MailContact>> AllAsync(CancellationToken ct);

    Task<ContactAnswer> MakeAsync(MailContact contact, CancellationToken ct);

    // What of it is the same in both is left as it is.
    Task<ContactAnswer> ChangeAsync(MailContact was, MailContact contact, CancellationToken ct);

    Task<ContactAnswer> RemoveAsync(string id, CancellationToken ct);
}

// The contacts of a person's mailboxes, as they were last read: when somebody asks about them, and never for a question
// about mail. They are changed as messages are, by an operation (IMailFiling).
public interface IMailContactBook
{
    // Whether whoever keeps the mailbox has contacts at all.
    bool AreKept(Account owner, IndexedMailbox mailbox);

    // `anew`: as they are now, for what is changed by them. Never throws for a provider that is away: what is kept answers.
    Task<KnownContacts> AllAsync(Account owner, IndexedMailbox mailbox, bool anew, CancellationToken ct);
}
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Domain.Contracts;

// Changes to a person's messages and mail folders, each made as an operation that is kept for a while: what was where, and how far it got.
// Another person's mailbox, or an operation there, answers as one that is not there.
public interface IMailFiling
{
    // The most messages one operation changes.
    int MostMessages { get; }

    // How long one is known, and can be put back.
    TimeSpan Kept { get; }

    // Begins it, and answers once it ends or once it has gone on for as long as an answer waits: it goes on then. A step
    // whose message is not as it says is left alone. Null where the mailbox is not there.
    Task<MailOperation?> BeginAsync(
        Account owner, string mailboxId, string what, IReadOnlyList<MailStep> steps, TimeSpan? within, CancellationToken ct);

    // Folders made, each in the one before it and the first in `under` (an index's own number, or MailStep.AtTheTop), as an
    // operation that says which were. Null where the mailbox is not there.
    Task<MailOperation?> MakeFoldersAsync(
        Account owner, string mailboxId, string what, int under, IReadOnlyList<string> names, TimeSpan? within, CancellationToken ct);

    // Puts back everything these did that nobody changed since, as an operation of its own. One that goes on is stopped.
    Task<MailUndoing> UndoAsync(
        Account owner, string mailboxId, IReadOnlyCollection<int> operations, TimeSpan? within, CancellationToken ct);

    // Newest first.
    Task<IReadOnlyList<MailOperation>> OperationsAsync(Account owner, string mailboxId, CancellationToken ct);

    Task<IReadOnlyList<MailStep>> StepsAsync(Account owner, string mailboxId, int operation, CancellationToken ct);
}
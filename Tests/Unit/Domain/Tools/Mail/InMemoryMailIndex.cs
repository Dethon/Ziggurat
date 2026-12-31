using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Tests.Unit.Domain.Tools.Mail;

// One mailbox, whoever asks: an inbox of this many messages, a minute apart back from the newest.
internal sealed class InMemoryMailIndex(int messages, DateTimeOffset newest) : IMailIndex
{
    private readonly IReadOnlyList<IndexedMessage> _messages =
    [
        .. Enumerable.Range(1, messages).Select(number => new IndexedMessage
        {
            Number = number, ProviderId = $"m-{number}", FolderId = 1, ThreadId = $"thread {number}", ReceivedAt = newest.AddMinutes(1 - number),
            FromName = "Iberdrola", FromAddress = "facturas@iberdrola.example", To = "Ana <ana@outlook.example>", Cc = "",
            Subject = $"message {number}", IsRead = false, IsFlagged = false, IsDraft = false, HasAttachments = false,
            Importance = MailImportance.Normal, Categories = "", Preview = ""
        })
    ];

    public Task<IReadOnlyList<IndexedMailbox>> MailboxesAsync(Account owner, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IndexedMailbox>>(
            [new IndexedMailbox("link-1", "outlook", MailProviders.Outlook, "ana@outlook.example") { BegunAt = newest, RefreshedAt = newest }]);

    public Task<IReadOnlyList<IndexedFolder>> FoldersAsync(Account owner, string mailboxId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IndexedFolder>>(
            [new IndexedFolder(1, "f-inbox", null, "Inbox", MailFolderRole.Inbox, IsCopied: true, CopiedBackTo: newest)]);

    public Task<IReadOnlyList<IndexedMessage>> MessagesAsync(
        Account owner, string mailboxId, IReadOnlyCollection<int> folders, CancellationToken ct) =>
        Task.FromResult(folders.Contains(1) ? _messages : []);

    public Task<IndexedMessage?> MessageAsync(Account owner, string mailboxId, int number, CancellationToken ct) =>
        Task.FromResult(number <= messages ? _messages[number - 1] : null);

    public Task<IReadOnlyList<IndexedMessage>> ThreadAsync(Account owner, string mailboxId, string threadId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IndexedMessage>>([.. _messages.Where(message => message.ThreadId == threadId)]);
}

internal sealed class NoMailUpkeep : IMailUpkeep
{
    public Task<IReadOnlyDictionary<string, MailTrouble>> FreshenAsync(Account owner, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, MailTrouble>>(new Dictionary<string, MailTrouble>());
}

// Answers what each message says, and nothing else.
internal sealed class InMemoryMailbox : IMailProviders, IMailProvider
{
    public IMailProvider Open(LinkedMailbox mailbox) => this;

    public Task<IReadOnlyList<MailBody?>> BodiesAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MailBody?>>([.. ids.Select(id => new MailBody(id, $"text of {id}", IsHtml: false, $"<{id}@mail.example>"))]);

    public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<FolderAnswer>> ChangesAsync(IReadOnlyList<FolderCursor> asked, CancellationToken ct) =>
        throw new NotSupportedException();
}
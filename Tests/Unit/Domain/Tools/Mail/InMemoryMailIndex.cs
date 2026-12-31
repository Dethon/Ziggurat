using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;

namespace Tests.Unit.Domain.Tools.Mail;

// One mailbox, whoever asks: an inbox of this many messages, a minute apart back from the newest, the first of them with files.
internal sealed class InMemoryMailIndex(int messages, DateTimeOffset newest, int withFiles = 0) : IMailIndex
{
    private readonly IReadOnlyList<IndexedMessage> _messages =
    [
        .. Enumerable.Range(1, messages).Select(number => new IndexedMessage
        {
            Number = number, ProviderId = $"m-{number}", FolderId = 1, ThreadId = $"thread {number}", ReceivedAt = newest.AddMinutes(1 - number),
            FromName = "Iberdrola", FromAddress = "facturas@iberdrola.example", To = "Ana <ana@outlook.example>", Cc = "",
            Subject = $"message {number}", IsRead = false, IsFlagged = false, IsDraft = false, HasAttachments = number <= withFiles,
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

    public Task<IReadOnlyList<IndexedMessage>> NumberedAsync(
        Account owner, string mailboxId, IReadOnlyCollection<int> numbers, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IndexedMessage>>([.. _messages.Where(message => numbers.Contains(message.Number))]);

    public Task<IReadOnlyList<IndexedMessage>> FindAsync(
        Account owner, string mailboxId, IReadOnlyCollection<string> providerIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IndexedMessage>>([.. _messages.Where(message => providerIds.Contains(message.ProviderId))]);

    public Task<IReadOnlyList<IndexedMessage>> ThreadAsync(Account owner, string mailboxId, string threadId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IndexedMessage>>([.. _messages.Where(message => message.ThreadId == threadId)]);
}

internal sealed class NoMailUpkeep : IMailUpkeep
{
    public Task<IReadOnlyDictionary<string, MailTrouble>> FreshenAsync(Account owner, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, MailTrouble>>(new Dictionary<string, MailTrouble>());
}

// Answers what each message says and the one file that came with it, and nothing else.
internal sealed class InMemoryMailbox(Func<string, (string Name, byte[] Bytes)?>? files = null) : IMailProviders, IMailProvider
{
    public IMailProvider Open(LinkedMailbox mailbox) => this;

    public Task<IReadOnlyList<MailBody?>> BodiesAsync(IReadOnlyList<string> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MailBody?>>([.. ids.Select(id => new MailBody(id, $"text of {id}", IsHtml: false, $"<{id}@mail.example>"))]);

    public Task<IReadOnlyList<MailAttachment>?> AttachmentsAsync(string id, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MailAttachment>?>(files?.Invoke(id) is { } file
            ? [new MailAttachment("a-1", file.Name, "application/octet-stream", file.Bytes.Length + 186, IsInline: false, MailAttachmentKind.File)]
            : []);

    public Task<AttachmentContent?> OpenAsync(string id, MailAttachment attachment, CancellationToken ct) =>
        Task.FromResult<AttachmentContent?>(files?.Invoke(id) is { } file ? new AttachmentContent.File(file.Bytes) : null);

    public Task<MailFound> SearchAsync(IReadOnlyList<string> words, IReadOnlyList<string> folders, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<MailFolder>> FoldersAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<MailChanged>> ChangeAsync(IReadOnlyList<MailChange> changes, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<MailFolder?> MakeFolderAsync(string? parentId, string name, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<FolderAnswer>> ChangesAsync(IReadOnlyList<FolderCursor> asked, CancellationToken ct) =>
        throw new NotSupportedException();
}
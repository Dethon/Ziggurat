using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Tools.Mail;
using Domain.Tools.Mail.Drafting;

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

    public long MostFileBytes => throw new NotSupportedException();

    public Task<DraftAnswer> MakeDraftAsync(DraftParts parts, CancellationToken ct) => throw new NotSupportedException();

    public Task<DraftAnswer> AnswerAsync(string id, bool toAll, CancellationToken ct) => throw new NotSupportedException();

    public Task<DraftAnswer> DraftAsync(string id, CancellationToken ct) => throw new NotSupportedException();

    public Task<DraftAnswer> ChangeDraftAsync(string id, string version, DraftParts parts, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<ChangeEnd> AttachAsync(string id, DraftAttachment file, CancellationToken ct) => throw new NotSupportedException();

    public Task<ChangeEnd> DetachAsync(string id, string attachmentId, CancellationToken ct) => throw new NotSupportedException();

    public Task<DraftSending> SendAsync(string id, CancellationToken ct) => throw new NotSupportedException();

    public IMailRules? Rules => null;

    public IMailContacts? Contacts => null;
}

internal sealed class NoContacts : IMailContactBook
{
    public bool AreKept(Account owner, IndexedMailbox mailbox) => false;

    public Task<KnownContacts> AllAsync(Account owner, IndexedMailbox mailbox, bool anew, CancellationToken ct) => throw new NotSupportedException();
}

// Keeps the drafts it is given, as they were written, and the files that go with them.
internal sealed class InMemoryDrafts(DateTimeOffset now) : IMailDrafts
{
    private readonly List<(KeptDraft Draft, DraftFile Says, Dictionary<string, byte[]> Files)> _kept = [];

    public IReadOnlyList<(string Name, DraftFile Says, IReadOnlyDictionary<string, byte[]> Files)> Kept =>
        [.. _kept.Select(one => (one.Draft.Name, one.Says, (IReadOnlyDictionary<string, byte[]>)one.Files))];

    public long MostFileBytes(Account owner, IndexedMailbox mailbox) => 36 * 1024 * 1024;

    public Task<IReadOnlyList<KeptDraft>> AllAsync(Account owner, string mailboxId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<KeptDraft>>([.. _kept.Select(one => one.Draft)]);

    public Task<WrittenDraft> ReadAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, CancellationToken ct) =>
        Task.FromResult(new WrittenDraft(ChangeEnd.Done, _kept[At(draft)].Says));

    public Task<WrittenDraft> BeginAsync(
        Account owner, IndexedMailbox mailbox, string name, DraftFile what, IndexedMessage? answered, CancellationToken ct)
    {
        var number = 1_000_000 + _kept.Count;
        var it = new IndexedMessage
        {
            Number = number, ProviderId = $"d-{number}", FolderId = 1, ThreadId = $"thread {number}", ReceivedAt = now, FromName = "", FromAddress = "",
            To = "", Cc = "", Subject = what.Subject ?? "", IsRead = true, IsFlagged = false, IsDraft = true, HasAttachments = false,
            Importance = MailImportance.Normal, Categories = "", Preview = ""
        };
        _kept.Add((new KeptDraft(name, it, answered?.Number, "1"), what, []));
        return Task.FromResult(new WrittenDraft(ChangeEnd.Done, what));
    }

    public Task<WrittenDraft> WriteAsync(
        Account owner, IndexedMailbox mailbox, KeptDraft draft, DraftFile what, WrittenDraft? asRead, CancellationToken ct)
    {
        _kept[At(draft)] = _kept[At(draft)] with { Says = what, Draft = draft with { Written = $"{draft.Written}+" } };
        return Task.FromResult(new WrittenDraft(ChangeEnd.Done, what));
    }

    public Task<ChangeEnd> AttachAsync(
        Account owner, IndexedMailbox mailbox, KeptDraft draft, string name, byte[] bytes, AttachedFile? instead, CancellationToken ct)
    {
        _kept[At(draft)].Files[name] = bytes;
        return Task.FromResult(ChangeEnd.Done);
    }

    public Task<ChangeEnd> DetachAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, AttachedFile file, CancellationToken ct)
    {
        _kept[At(draft)].Files.Remove(file.Name);
        return Task.FromResult(ChangeEnd.Done);
    }

    public Task<DraftToSend?> ToSendAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<DraftSending> SendAsync(Account owner, IndexedMailbox mailbox, KeptDraft draft, string seal, CancellationToken ct) =>
        throw new NotSupportedException();

    private int At(KeptDraft draft) => _kept.FindIndex(one => one.Draft.It.Number == draft.It.Number);
}
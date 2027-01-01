using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Microsoft.EntityFrameworkCore;

namespace McpServerMail.Store;

public sealed class SqliteMailIndex(MailStore store) : IMailIndex
{
    public async Task<IReadOnlyList<IndexedMailbox>> MailboxesAsync(Account owner, CancellationToken ct)
    {
        await using var db = store.For(owner);
        return await db.Mailboxes
            .OrderBy(m => m.Id)
            .Select(m => new IndexedMailbox(m.LinkId, m.Directory, m.Provider, m.Address)
            {
                BegunAt = m.BegunAt, RefreshedAt = m.RefreshedAt, Ended = m.Ended
            })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<IndexedFolder>> FoldersAsync(Account owner, string mailboxId, CancellationToken ct)
    {
        await using var db = store.For(owner);
        return await db.Folders
            .Where(f => f.Mailbox.LinkId == mailboxId)
            .Select(f => new IndexedFolder(f.Id, f.ProviderId, f.ParentId, f.Name, f.Role, f.IsCopied, f.CopiedBackTo) { IsOwn = f.IsOwn })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<IndexedMessage>> MessagesAsync(
        Account owner, string mailboxId, IReadOnlyCollection<int> folders, CancellationToken ct)
    {
        await using var db = store.For(owner);
        return await Indexed(db.Messages
                .Where(m => m.Mailbox.LinkId == mailboxId && m.FolderId != null && folders.Contains(m.FolderId.Value))
                .OrderByDescending(m => m.ReceivedAt).ThenBy(m => m.Number))
            .ToListAsync(ct);
    }

    public async Task<IndexedMessage?> MessageAsync(Account owner, string mailboxId, int number, CancellationToken ct)
    {
        await using var db = store.For(owner);
        return await Indexed(db.Messages.Where(m => m.Mailbox.LinkId == mailboxId && m.Number == number)).SingleOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<IndexedMessage>> NumberedAsync(
        Account owner, string mailboxId, IReadOnlyCollection<int> numbers, CancellationToken ct)
    {
        await using var db = store.For(owner);
        return await Indexed(db.Messages.Where(m => m.Mailbox.LinkId == mailboxId && numbers.Contains(m.Number))).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<IndexedMessage>> FindAsync(
        Account owner, string mailboxId, IReadOnlyCollection<string> providerIds, CancellationToken ct)
    {
        await using var db = store.For(owner);
        return await Indexed(db.Messages
                .Where(m => m.Mailbox.LinkId == mailboxId && m.FolderId != null && providerIds.Contains(m.ProviderId))
                .OrderByDescending(m => m.ReceivedAt).ThenBy(m => m.Number))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<IndexedMessage>> ThreadAsync(
        Account owner, string mailboxId, string threadId, CancellationToken ct)
    {
        await using var db = store.For(owner);
        return await Indexed(db.Messages
                .Where(m => m.Mailbox.LinkId == mailboxId && m.ThreadId == threadId && m.FolderId != null && !m.IsDraft)
                .OrderBy(m => m.ReceivedAt).ThenBy(m => m.Number))
            .ToListAsync(ct);
    }

    internal static IQueryable<IndexedMessage> Indexed(IQueryable<Message> messages) => messages.Select(m => new IndexedMessage
    {
        Number = m.Number,
        ProviderId = m.ProviderId,
        FolderId = m.FolderId,
        ThreadId = m.ThreadId,
        ReceivedAt = m.ReceivedAt,
        FromName = m.FromName,
        FromAddress = m.FromAddress,
        To = m.To,
        Cc = m.Cc,
        Subject = m.Subject,
        IsRead = m.IsRead,
        IsFlagged = m.IsFlagged,
        IsDraft = m.IsDraft,
        HasAttachments = m.HasAttachments,
        Importance = m.Importance,
        Categories = m.Categories,
        Preview = m.Preview
    });
}
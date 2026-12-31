using System.Security.Cryptography;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Microsoft.EntityFrameworkCore;

namespace McpServerMail.Store;

// What is written to the index: the mailboxes as they are linked, and each one's folders and messages as its provider
// answers them. One mailbox is written by one caller at a time (MailUpkeep).
public sealed class MailIndexWriter(MailStore store, IDbContextFactory<MailDbContext> contexts, TimeProvider clock)
{
    private const int MostRecipients = 50;

    // Where a mailbox's numbers begin: anywhere among those whose key has five characters. Begun at one, a mailbox linked
    // again, or an index filled again, would give the keys an old conversation still holds to other messages.
    private const int FirstNumberFrom = 36 * 36 * 36 * 36;
    private const int FirstNumberBelow = 50_000_000;

    // A mailbox no longer linked goes with everything kept of it.
    public async Task KeepLinkedAsync(IReadOnlyList<LinkedMailbox> linked, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var kept = await db.Mailboxes.IgnoreQueryFilters().ToListAsync(ct);
        var ids = linked.Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        db.Mailboxes.RemoveRange(kept.Where(mailbox => !ids.Contains(mailbox.LinkId)));
        // An effect on each row that is there, with nothing to select.
        foreach (var (mailbox, link) in kept.Join(linked, mailbox => mailbox.LinkId, link => link.Id, (mailbox, link) => (mailbox, link)))
        {
            (mailbox.Address, mailbox.Ended, mailbox.Stopped) = (link.Address, link.Ended, link.Stopped);
        }

        // Each takes the first directory free among its person's, those added before it here included.
        foreach (var link in linked.ExceptBy(kept.Select(mailbox => mailbox.LinkId), l => l.Id))
        {
            db.Mailboxes.Add(new Mailbox
            {
                LinkId = link.Id,
                TenantId = link.HouseholdId,
                UserId = link.UserId,
                Provider = link.Provider,
                Address = link.Address,
                Ended = link.Ended,
                Stopped = link.Stopped,
                LastNumber = RandomNumberGenerator.GetInt32(FirstNumberFrom, FirstNumberBelow),
                Directory = DirectoryFor(link, [.. db.Mailboxes.Local
                    .Where(m => m.TenantId == link.HouseholdId && m.UserId == link.UserId && db.Entry(m).State != EntityState.Deleted)
                    .Select(m => m.Directory)])
            });
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<Mailbox>> MailboxesAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().OrderBy(m => m.Id).ToListAsync(ct);
    }

    public async Task KeepFoldersAsync(Mailbox mailbox, IReadOnlyList<MailFolder> folders, CancellationToken ct)
    {
        await using var db = For(mailbox);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();
        var kept = await db.Folders.Where(f => f.MailboxId == mailbox.Id).ToDictionaryAsync(f => f.ProviderId, ct);
        var gone = kept.Values.ExceptBy(folders.Select(f => f.Id), f => f.ProviderId).ToList();
        var goneIds = gone.Select(f => (int?)f.Id).ToList();
        await db.Messages.Where(m => goneIds.Contains(m.FolderId)).ExecuteUpdateAsync(
            set => set.SetProperty(m => m.FolderId, (int?)null).SetProperty(m => m.LeftAt, now), ct);
        db.Folders.RemoveRange(gone);
        foreach (var folder in folders)
        {
            if (kept.GetValueOrDefault(folder.Id) is { } known)
            {
                (known.ParentId, known.Name, known.Role) = (folder.ParentId, folder.Name, folder.Role);
            }
            else
            {
                db.Folders.Add(new Folder
                {
                    MailboxId = mailbox.Id, ProviderId = folder.Id, ParentId = folder.ParentId, Name = folder.Name, Role = folder.Role
                });
            }
        }

        (await db.Mailboxes.SingleAsync(m => m.Id == mailbox.Id, ct)).FoldersAt = now;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    // The folder whose first copy has reached back the least, so that everything newer than what is said to be missing is
    // here, whatever folder it is in; the mailbox's own first among those not begun. Null once every folder is copied.
    public async Task<Folder?> NextToCopyAsync(Mailbox mailbox, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var filling = await db.Folders.AsNoTracking().Where(f => f.MailboxId == mailbox.Id && !f.IsCopied).ToListAsync(ct);
        return filling
            .OrderByDescending(f => f.CopiedBackTo ?? DateTimeOffset.MaxValue)
            .ThenBy(f => f.Role ?? (MailFolderRole)int.MaxValue)
            .ThenBy(f => f.Id)
            .FirstOrDefault();
    }

    // One page of a folder's changes, and where to go on from, together or not at all.
    public async Task KeepAsync(Folder folder, Mailbox mailbox, MailChanges changes, CancellationToken ct)
    {
        await using var db = For(mailbox);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var row = await db.Mailboxes.SingleAsync(m => m.Id == mailbox.Id, ct);
        var place = await db.Folders.SingleAsync(f => f.Id == folder.Id, ct);
        var arrived = changes.Messages.Select(m => m.Id).ToList();
        var known = await db.Messages
            .Where(m => m.MailboxId == mailbox.Id && arrived.Contains(m.ProviderId))
            .ToDictionaryAsync(m => m.ProviderId, ct);
        foreach (var envelope in changes.Messages.Where(m => m.IsWhole || known.ContainsKey(m.Id)))
        {
            if (!known.TryGetValue(envelope.Id, out var message))
            {
                message = new Message { MailboxId = mailbox.Id, Number = ++row.LastNumber, ProviderId = envelope.Id };
                known[envelope.Id] = message;
                db.Messages.Add(message);
            }

            (message.FolderId, message.LeftAt) = (place.Id, null);
            Lay(envelope, message);
        }

        // Only what is still here: one that already arrived in another folder is there.
        await db.Messages.Where(m => m.MailboxId == mailbox.Id && m.FolderId == place.Id && changes.Left.Contains(m.ProviderId))
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.FolderId, (int?)null).SetProperty(m => m.LeftAt, clock.GetUtcNow()), ct);

        if (!place.IsCopied)
        {
            place.CopiedBackTo = changes.Messages.Select(m => m.ReceivedAt).Append(place.CopiedBackTo).Min();
            place.IsCopied = !changes.More;
        }

        place.Cursor = changes.Cursor;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    // Its messages stay, and with them their keys: what the copy comes to again is laid over them.
    public async Task CopyAgainAsync(Folder folder, Mailbox mailbox, CancellationToken ct)
    {
        await using var db = For(mailbox);
        await db.Folders.Where(f => f.Id == folder.Id).ExecuteUpdateAsync(set => set
            .SetProperty(f => f.Cursor, (string?)null)
            .SetProperty(f => f.IsCopied, false)
            .SetProperty(f => f.CopiedBackTo, (DateTimeOffset?)null), ct);
    }

    private MailDbContext For(Mailbox mailbox) => store.For(new Account(mailbox.TenantId, mailbox.UserId));

    private static void Lay(MailEnvelope envelope, Message message)
    {
        message.ThreadId = envelope.ThreadId ?? message.ThreadId;
        message.ReceivedAt = envelope.ReceivedAt ?? message.ReceivedAt;
        message.FromName = envelope.From?.Name ?? message.FromName;
        message.FromAddress = envelope.From?.Address.ToLowerInvariant() ?? message.FromAddress;
        message.To = envelope.To is { } to ? Written(to) : message.To;
        message.Cc = envelope.Cc is { } cc ? Written(cc) : message.Cc;
        message.Subject = envelope.Subject ?? message.Subject;
        message.IsRead = envelope.IsRead ?? message.IsRead;
        message.IsFlagged = envelope.IsFlagged ?? message.IsFlagged;
        message.IsDraft = envelope.IsDraft ?? message.IsDraft;
        message.HasAttachments = envelope.HasAttachments ?? message.HasAttachments;
        message.Importance = envelope.Importance ?? message.Importance;
        message.Categories = envelope.Categories is { } categories ? string.Join(", ", categories) : message.Categories;
    }

    private static string Written(IReadOnlyList<MailAddress> addresses) =>
        string.Join(", ", addresses.Take(MostRecipients).Select(address =>
            address.Name.Length == 0 || address.Name.Equals(address.Address, StringComparison.OrdinalIgnoreCase)
                ? address.Address
                : $"{address.Name} <{address.Address}>"))
        + (addresses.Count > MostRecipients ? $", and {addresses.Count - MostRecipients} more" : "");

    // The provider's name; a person's second mailbox there is told by the words before its `@`.
    private static string DirectoryFor(LinkedMailbox link, IReadOnlyCollection<string> taken)
    {
        var words = string.Concat(link.Address.Split('@')[0].ToLowerInvariant()
            .Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')).Trim('.');
        var named = words.Length == 0 ? link.Provider : $"{link.Provider}-{words}";
        return Enumerable.Range(2, taken.Count + 1).Select(n => $"{named}-{n}")
            .Prepend(named)
            .Prepend(link.Provider)
            .First(name => !taken.Contains(name));
    }
}
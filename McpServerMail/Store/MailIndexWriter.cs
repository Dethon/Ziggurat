using System.Security.Cryptography;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Reading;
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
        var kept = await db.Folders.Where(f => f.MailboxId == mailbox.Id).ToDictionaryAsync(f => f.ProviderId, ct);
        var gone = kept.Values.ExceptBy(folders.Select(f => f.Id), f => f.ProviderId).ToList();
        var goneIds = gone.Select(f => (int?)f.Id).ToList();
        await LeaveAsync(db.Messages.Where(m => goneIds.Contains(m.FolderId)), ct);
        db.Folders.RemoveRange(gone);
        foreach (var folder in folders)
        {
            if (kept.GetValueOrDefault(folder.Id) is { } known)
            {
                (known.ParentId, known.Name, known.Role, known.IsOwn) = (folder.ParentId, folder.Name, folder.Role, folder.IsOwn);
            }
            else
            {
                db.Folders.Add(new Folder
                {
                    MailboxId = mailbox.Id, ProviderId = folder.Id, ParentId = folder.ParentId, Name = folder.Name, Role = folder.Role,
                    IsOwn = folder.IsOwn
                });
            }
        }

        (await db.Mailboxes.SingleAsync(m => m.Id == mailbox.Id, ct)).BegunAt ??= clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<Folder>> FoldersAsync(Mailbox mailbox, CancellationToken ct)
    {
        await using var db = For(mailbox);
        return await db.Folders.AsNoTracking().Where(f => f.MailboxId == mailbox.Id).OrderBy(f => f.Id).ToListAsync(ct);
    }

    // The folder whose first copy has reached back the least, so that everything newer than what is said to be missing is
    // here, whatever folder it is in; the mailbox's own first among those not begun. Null once every folder is copied.
    public async Task<Folder?> NextToCopyAsync(Mailbox mailbox, CancellationToken ct)
    {
        return (await FoldersAsync(mailbox, ct))
            .Where(f => !f.IsCopied)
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
        // Removed while it was asked about.
        if (await db.Folders.SingleOrDefaultAsync(f => f.Id == folder.Id, ct) is not { } place)
        {
            return;
        }

        var row = await db.Mailboxes.SingleAsync(m => m.Id == mailbox.Id, ct);
        var arrived = changes.Messages.Select(m => m.Id).ToList();
        var known = await db.Messages
            .Where(m => m.MailboxId == mailbox.Id && arrived.Contains(m.ProviderId))
            .ToDictionaryAsync(m => m.ProviderId, ct);
        foreach (var envelope in changes.Messages.Where(m => m.IsWhole || known.ContainsKey(m.Id)))
        {
            known[envelope.Id] = Put(envelope, known.GetValueOrDefault(envelope.Id), place, row, db);
        }

        // Only what is still here: one that already arrived in another folder is there.
        await LeaveAsync(db.Messages.Where(m =>
            m.MailboxId == mailbox.Id && m.FolderId == place.Id && changes.Left.Contains(m.ProviderId)), ct);

        if (!place.IsCopied)
        {
            place.CopiedBackTo = changes.Messages.Select(m => m.ReceivedAt).Append(place.CopiedBackTo).Min();
            place.IsCopied = !changes.More;
        }

        place.Cursor = changes.Cursor;
        var isReadToItsEnd = place.IsReadAgain && !changes.More;
        place.IsReadAgain &= changes.More;
        await db.SaveChangesAsync(ct);
        if (isReadToItsEnd)
        {
            await LeaveAsync(db.Messages.Where(m => m.FolderId == place.Id && m.IsDoubted), ct);
        }

        await transaction.CommitAsync(ct);
    }

    // One message as its provider answered it to a change made here, and its number. Null for one of a folder, or a message,
    // that nobody here knows of yet: the next reading brings it.
    public async Task<int?> KeepAsync(Mailbox mailbox, string? folderId, MailEnvelope envelope, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var row = await db.Mailboxes.SingleAsync(m => m.Id == mailbox.Id, ct);
        var known = await db.Messages.SingleOrDefaultAsync(m => m.MailboxId == mailbox.Id && m.ProviderId == envelope.Id, ct);
        if (folderId is not null && await db.Folders.SingleOrDefaultAsync(f => f.MailboxId == mailbox.Id && f.ProviderId == folderId, ct) is { } place
            && (envelope.IsWhole || known is not null))
        {
            known = Put(envelope, known, place, row, db);
        }
        else if (known is not null)
        {
            Lay(envelope, known);
        }

        await db.SaveChangesAsync(ct);
        return known?.Number;
    }

    private static Message Put(MailEnvelope envelope, Message? known, Folder place, Mailbox row, MailDbContext db)
    {
        var message = known
                      ?? db.Messages.Add(new Message { MailboxId = row.Id, Number = ++row.LastNumber, ProviderId = envelope.Id }).Entity;
        (message.FolderId, message.LeftAt, message.IsDoubted) = (place.Id, null, false);
        Lay(envelope, message);
        return message;
    }

    // Read again from its start. Its messages stay, and with them their keys: what is come to again is laid over them, and
    // what is not left while nobody could say so.
    public async Task ReadAgainAsync(Folder folder, Mailbox mailbox, CancellationToken ct)
    {
        await using var db = For(mailbox);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Messages.Where(m => m.FolderId == folder.Id).ExecuteUpdateAsync(set => set.SetProperty(m => m.IsDoubted, true), ct);
        await db.Folders.Where(f => f.Id == folder.Id).ExecuteUpdateAsync(set => set
            .SetProperty(f => f.Cursor, (string?)null)
            .SetProperty(f => f.IsReadAgain, true)
            .SetProperty(f => f.CopiedBackTo, f => f.IsCopied ? f.CopiedBackTo : null), ct);
        await transaction.CommitAsync(ct);
    }

    // The mailbox was, at that moment, as it is here. The first time is the end of its first copy, which is as old as its
    // beginning.
    public async Task RefreshedAsync(Mailbox mailbox, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = For(mailbox);
        await db.Mailboxes.Where(m => m.Id == mailbox.Id).ExecuteUpdateAsync(set => set.SetProperty(m => m.RefreshedAt, at), ct);
    }

    public async Task ForgetLeftAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await db.Messages.IgnoreQueryFilters().Where(m => m.LeftAt != null && m.LeftAt < before).ExecuteDeleteAsync(ct);
        await db.Contacts.IgnoreQueryFilters().Where(c => c.LeftAt != null && c.LeftAt < before).ExecuteDeleteAsync(ct);
    }

    private async Task LeaveAsync(IQueryable<Message> messages, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await messages.ExecuteUpdateAsync(
            set => set.SetProperty(m => m.FolderId, (int?)null).SetProperty(m => m.LeftAt, now).SetProperty(m => m.IsDoubted, false), ct);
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
        // Judged before they are written: neither the index nor a listing made from it ever holds a code.
        message.Subject = envelope.Subject is { } subject ? MessageText.Line(subject, about: envelope.Preview ?? message.Preview) : message.Subject;
        message.Preview = envelope.Preview is { } preview ? MessageText.Line(preview, about: message.Subject) : message.Preview;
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
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Contacts;
using Microsoft.EntityFrameworkCore;

namespace McpServerMail.Store;

// The contacts of each mailbox, whole, as they were last read. One mailbox is written by one caller at a time (MailUpkeep).
public sealed class MailContactStore(MailStore store, TimeProvider clock)
{
    // Every contact there is: one kept here and not among them has left.
    public async Task KeepAsync(Mailbox mailbox, IReadOnlyList<MailContact> all, DateTimeOffset asOf, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var row = await db.Mailboxes.SingleAsync(m => m.Id == mailbox.Id, ct);
        var known = await db.Contacts.Where(c => c.MailboxId == mailbox.Id).ToDictionaryAsync(c => c.ProviderId, ct);
        foreach (var contact in all)
        {
            var kept = known.GetValueOrDefault(contact.Id)
                       ?? db.Contacts.Add(new Contact { MailboxId = mailbox.Id, Number = ++row.LastNumber, ProviderId = contact.Id }).Entity;
            (kept.Text, kept.LeftAt) = (ContactFile.Write(contact), null);
        }

        foreach (var gone in known.Values.ExceptBy(all.Select(contact => contact.Id), contact => contact.ProviderId))
        {
            gone.LeftAt ??= clock.GetUtcNow();
        }

        row.ContactsReadAt = asOf;
        await db.SaveChangesAsync(ct);
    }

    // As they are listed, by what they are called.
    public async Task<(IReadOnlyList<IndexedContact> All, DateTimeOffset? ReadAt)> AllAsync(Account owner, string mailboxId, CancellationToken ct)
    {
        await using var db = store.For(owner);
        var readAt = await db.Mailboxes.Where(m => m.LinkId == mailboxId).Select(m => m.ContactsReadAt).SingleOrDefaultAsync(ct);
        var kept = await db.Contacts.AsNoTracking().Where(c => c.Mailbox.LinkId == mailboxId && c.LeftAt == null).ToListAsync(ct);
        return (
            [
                .. kept.Select(contact => new IndexedContact(contact.Number, ContactFile.Kept(contact.Text, contact.ProviderId)))
                    .OrderBy(contact => ContactParts.LabelOf(contact.It), StringComparer.InvariantCultureIgnoreCase)
                    .ThenBy(contact => contact.Number)
            ], readAt);
    }

    private MailDbContext For(Mailbox mailbox) => store.For(new Account(mailbox.TenantId, mailbox.UserId));
}
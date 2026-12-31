using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Microsoft.EntityFrameworkCore;

namespace McpServerMail.Store;

// Which of a mailbox's drafts were begun here, and what tells whether anybody else changed one since. Nothing they say.
public sealed class MailDraftStore(MailStore store)
{
    public async Task<IReadOnlyList<KeptDraft>> AllAsync(Account owner, string mailboxId, CancellationToken ct)
    {
        await using var db = store.For(owner);
        var drafts = await db.Drafts
            .Where(d => d.Message.Mailbox.LinkId == mailboxId && d.Message.IsDraft && d.Message.FolderId != null)
            .ToListAsync(ct);
        var numbers = drafts.Select(d => d.Number).ToList();
        var messages = await SqliteMailIndex
            .Indexed(db.Messages.Where(m => m.Mailbox.LinkId == mailboxId && numbers.Contains(m.Number)))
            .ToDictionaryAsync(m => m.Number, ct);
        return
        [
            .. drafts.Where(d => messages.ContainsKey(d.Number)).OrderByDescending(d => d.Number)
                .Select(d => new KeptDraft(d.Name, messages[d.Number], d.Answers, d.Written) { TriedAt = d.TriedAt })
        ];
    }

    public async Task BeginAsync(Mailbox mailbox, int number, string name, int? answers, string written, CancellationToken ct)
    {
        await using var db = For(mailbox);
        db.Drafts.Add(new Draft { MailboxId = mailbox.Id, Number = number, Name = name, Answers = answers, Written = written });
        await db.SaveChangesAsync(ct);
    }

    public async Task WroteAsync(Mailbox mailbox, int number, string written, CancellationToken ct)
    {
        await using var db = For(mailbox);
        await db.Drafts.Where(d => d.MailboxId == mailbox.Id && d.Number == number)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.Written, written), ct);
    }

    public async Task TriedAsync(Mailbox mailbox, int number, DateTimeOffset? at, CancellationToken ct)
    {
        await using var db = For(mailbox);
        await db.Drafts.Where(d => d.MailboxId == mailbox.Id && d.Number == number)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.TriedAt, at), ct);
    }

    private MailDbContext For(Mailbox mailbox) => store.For(new Account(mailbox.TenantId, mailbox.UserId));
}
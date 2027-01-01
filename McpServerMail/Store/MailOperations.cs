using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Tools.Mail.Contacts;
using Microsoft.EntityFrameworkCore;

namespace McpServerMail.Store;

// What is done to a mailbox's messages, folders and contacts from here: what was where, and how far it got. A step is written as asked before its
// provider is, and as done, on the message or the folder too, once it says so. Everything that writes is called where the mailbox's turn
// is held (MailUpkeep), so no page of what its provider says happened is laid over a change it was read before.
public sealed class MailOperations(MailStore store, IDbContextFactory<MailDbContext> contexts, TimeProvider clock)
{
    public async Task<int> BeginAsync(Mailbox mailbox, string what, IReadOnlyList<MailStep> steps, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var number = ++(await db.Mailboxes.SingleAsync(m => m.Id == mailbox.Id, ct)).LastNumber;
        db.Operations.Add(new Operation
        {
            MailboxId = mailbox.Id,
            Number = number,
            What = what,
            StartedAt = clock.GetUtcNow(),
            Steps = [.. steps.Select(Kept)]
        });
        await db.SaveChangesAsync(ct);
        return number;
    }

    // The next of its steps to ask for, in their order: messages many at once, a folder by itself, since what comes after it
    // may stand on it, and a contact too, which is asked for in another way. One that is not as the step has it is left alone,
    // and asked for by nobody. Empty once none waits.
    public async Task<IReadOnlyList<ClaimedStep>> ClaimAsync(Mailbox mailbox, int operation, int most, CancellationToken ct)
    {
        await using var db = For(mailbox);
        while (true)
        {
            var waiting = await db.Steps
                .Where(s => s.MailboxId == mailbox.Id && s.OperationNumber == operation && s.State == MailStepState.Waiting)
                .OrderBy(s => s.Place)
                .Take(most)
                .ToListAsync(ct);
            if (waiting.Count == 0)
            {
                return [];
            }

            var steps = GoesAlone(waiting[0]) ? waiting[..1] : waiting.TakeWhile(step => !GoesAlone(step)).ToList();
            var held = await HeldAsync(db, mailbox, steps, ct);
            // Each row's own state, with nothing to select.
            foreach (var step in steps)
            {
                step.State = held.StandingOf(step) switch
                {
                    MailStepState.Waiting when held.IsWithoutADestination(step) => MailStepState.FolderGone,
                    MailStepState.Waiting when step.Becomes == MailStep.NotMade && step.Of == MailAspect.Parent
                                               && await HoldsSomethingAsync(db, held.Folders[step.Number], ct) => MailStepState.ChangedSince,
                    MailStepState.Waiting => MailStepState.Asked,
                    MailStepState.Done => MailStepState.ChangedSince,
                    var state => state
                };
            }

            (await db.Operations.SingleAsync(o => o.MailboxId == mailbox.Id && o.Number == operation, ct)).AskedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
            var claimed = steps.Where(step => step.State == MailStepState.Asked).ToList();
            if (claimed.Count > 0)
            {
                return [.. claimed.Select(step => new ClaimedStep(step.Place, held.ChangeOf(step)))];
            }
        }
    }

    // What came of the steps asked for, and each message or folder as it is since.
    public async Task KeepAsync(
        Mailbox mailbox, int operation, IReadOnlyList<ClaimedStep> asked, IReadOnlyList<MailChanged> answers, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var places = asked.Select(step => step.Place).ToList();
        var steps = await db.Steps
            .Where(s => s.MailboxId == mailbox.Id && s.OperationNumber == operation && places.Contains(s.Place))
            .ToDictionaryAsync(s => s.Place, ct);
        var held = await HeldAsync(db, mailbox, steps.Values, ct);
        foreach (var (claimed, answer) in asked.Zip(answers))
        {
            var step = steps[claimed.Place];
            step.State = answer switch
            {
                MailChanged.Done => MailStepState.Done,
                MailChanged.Gone => MailStepState.Gone,
                MailChanged.FolderGone => MailStepState.FolderGone,
                MailChanged.NotYet => MailStepState.Waiting,
                MailChanged.Refused => MailStepState.Refused,
                _ => MailStepState.Asked
            };
            switch (step.State)
            {
                case MailStepState.Done:
                    held.Lay(step);
                    break;
                // A folder that is gone is left to the next reading of the mailbox, with all that was in it.
                case MailStepState.Gone when held.Messages.GetValueOrDefault(step.Number) is { } message && !IsOfAFolder(step):
                    (message.FolderId, message.LeftAt) = (null, clock.GetUtcNow());
                    break;
            }
        }

        await db.SaveChangesAsync(ct);
    }

    // What came of the one step of a contact that was asked for, and the contact as whoever keeps it has it since.
    public async Task KeepAsync(Mailbox mailbox, int operation, ClaimedStep asked, ContactAnswer answer, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var step = await db.Steps.SingleAsync(s => s.MailboxId == mailbox.Id && s.OperationNumber == operation && s.Place == asked.Place, ct);
        var kept = await db.Contacts.SingleOrDefaultAsync(c => c.MailboxId == mailbox.Id && c.Number == step.Number, ct);
        step.State = answer.End switch
        {
            ChangeEnd.Done => MailStepState.Done,
            ChangeEnd.Gone => MailStepState.Gone,
            ChangeEnd.Changed => MailStepState.ChangedSince,
            ChangeEnd.NotNow => MailStepState.Waiting,
            ChangeEnd.Refused => MailStepState.Refused,
            _ => MailStepState.Asked
        };
        if (answer is { End: ChangeEnd.Done, Contact: { } now })
        {
            if (kept is null)
            {
                step.Number = step.Number > 0 ? step.Number : ++(await db.Mailboxes.SingleAsync(m => m.Id == mailbox.Id, ct)).LastNumber;
                kept = db.Contacts.Add(new Contact { MailboxId = mailbox.Id, Number = step.Number, ProviderId = now.Id }).Entity;
            }

            (kept.ProviderId, kept.Text, kept.LeftAt) = (now.Id, ContactFile.Write(now), null);
            // As it was taken, which an undo is held to.
            step.TextBecomes = kept.Text;
        }
        else if (kept is not null && answer.End is ChangeEnd.Done or ChangeEnd.Gone)
        {
            kept.LeftAt = clock.GetUtcNow();
        }

        await db.SaveChangesAsync(ct);
    }

    // A folder its provider has just made, and that it was: the number it has here. There is nothing in it, so there is no
    // first copy to wait for.
    public async Task<int> MadeAsync(Mailbox mailbox, int operation, MailFolder made, int under, CancellationToken ct)
    {
        await using var db = For(mailbox);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var folder = await db.Folders.SingleOrDefaultAsync(f => f.MailboxId == mailbox.Id && f.ProviderId == made.Id, ct);
        if (folder is null)
        {
            folder = new Folder { MailboxId = mailbox.Id, ProviderId = made.Id, ParentId = made.ParentId, Name = made.Name, IsCopied = true };
            db.Folders.Add(folder);
            await db.SaveChangesAsync(ct);
        }

        var step = Kept(
            new MailStep(folder.Id, MailAspect.Parent, MailStep.NotMade, under) { State = MailStepState.Done },
            await db.Steps.CountAsync(s => s.MailboxId == mailbox.Id && s.OperationNumber == operation, ct));
        (step.MailboxId, step.OperationNumber) = (mailbox.Id, operation);
        db.Steps.Add(step);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return folder.Id;
    }

    public async Task EndAsync(Mailbox mailbox, int operation, MailStop? stop, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var now = clock.GetUtcNow();
        await db.Operations.Where(o => o.MailboxId == mailbox.Id && o.Number == operation).ExecuteUpdateAsync(
            set => set.SetProperty(o => o.EndedAt, now).SetProperty(o => o.StoppedBy, stop), ct);
    }

    // The mailbox is, as of that moment, as it is here: what was asked for before it, and never answered, was made or was not.
    // Its contacts are read apart from the rest.
    public Task SettleAsync(Mailbox mailbox, DateTimeOffset asOf, CancellationToken ct) => SettleAsync(mailbox, asOf, contacts: false, ct);

    public Task SettleContactsAsync(Mailbox mailbox, DateTimeOffset asOf, CancellationToken ct) => SettleAsync(mailbox, asOf, contacts: true, ct);

    private async Task SettleAsync(Mailbox mailbox, DateTimeOffset asOf, bool contacts, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var steps = await db.Steps
            .Where(s => s.MailboxId == mailbox.Id && s.State == MailStepState.Asked && s.Operation.AskedAt < asOf
                        && s.Of == MailAspect.Contact == contacts)
            .ToListAsync(ct);
        if (steps.Count == 0)
        {
            return;
        }

        var held = await HeldAsync(db, mailbox, steps, ct);
        foreach (var step in steps)
        {
            step.State = held.StandingOf(step);
            if (step.State == MailStepState.Done && held.MadeBy(step) is { } made)
            {
                (step.Number, step.TextBecomes) = (made.Number, made.Text);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    // Whatever was going on when this server last ended goes on no more.
    public async Task EndThoseLeftAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow();
        await db.Operations.IgnoreQueryFilters().Where(o => o.EndedAt == null).ExecuteUpdateAsync(
            set => set.SetProperty(o => o.EndedAt, now).SetProperty(o => o.StoppedBy, MailStop.ServerRestarted), ct);
    }

    public async Task ForgetAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await db.Operations.IgnoreQueryFilters().Where(o => o.EndedAt < before).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<MailOperation>> OperationsAsync(Account owner, string mailboxId, CancellationToken ct)
    {
        await using var db = store.For(owner);
        var steps = (await db.Steps
                .Where(s => s.Operation.Mailbox.LinkId == mailboxId)
                .GroupBy(s => new { s.OperationNumber, s.State })
                .Select(group => new { group.Key.OperationNumber, group.Key.State, Count = group.Count() })
                .ToListAsync(ct))
            .ToLookup(group => group.OperationNumber);
        return
        [
            .. (await db.Operations.AsNoTracking().Where(o => o.Mailbox.LinkId == mailboxId).OrderByDescending(o => o.Number).ToListAsync(ct))
                .Select(o => new MailOperation(o.Number, o.What, o.StartedAt)
                {
                    EndedAt = o.EndedAt, StoppedBy = o.StoppedBy, Steps = steps[o.Number].ToDictionary(group => group.State, group => group.Count)
                })
        ];
    }

    public async Task<IReadOnlyList<MailStep>> StepsAsync(Account owner, string mailboxId, int operation, CancellationToken ct)
    {
        await using var db = store.For(owner);
        return await db.Steps
            .Where(s => s.Operation.Mailbox.LinkId == mailboxId && s.OperationNumber == operation)
            .OrderBy(s => s.Place)
            .Select(s => new MailStep(s.Number, s.Of, s.Was, s.Becomes)
            {
                Names = s.Of == MailAspect.Name ? new MailRenaming(s.TextWas!, s.TextBecomes!) : null,
                Contact = s.Of == MailAspect.Contact ? new ContactChange(s.TextWas, s.TextBecomes) : null,
                State = s.State
            })
            .ToListAsync(ct);
    }

    private static OperationStep Kept(MailStep step, int place) => new()
    {
        Place = place, Number = step.Number, Of = step.Of, Was = step.Was, Becomes = step.Becomes,
        TextWas = step.Names?.Was ?? step.Contact?.Was, TextBecomes = step.Names?.Becomes ?? step.Contact?.Becomes, State = step.State
    };

    private static bool IsOfAFolder(OperationStep step) => step.Of is MailAspect.Parent or MailAspect.Name;

    private static bool GoesAlone(OperationStep step) => IsOfAFolder(step) || step.Of == MailAspect.Contact;

    // One not read to its end yet may hold what nobody here knows of.
    private static async Task<bool> HoldsSomethingAsync(MailDbContext db, Folder folder, CancellationToken ct) =>
        !folder.IsCopied
        || await db.Messages.AnyAsync(m => m.FolderId == folder.Id, ct)
        || await db.Folders.AnyAsync(f => f.MailboxId == folder.MailboxId && f.ParentId == folder.ProviderId, ct);

    private static async Task<Held> HeldAsync(MailDbContext db, Mailbox mailbox, IReadOnlyCollection<OperationStep> steps, CancellationToken ct)
    {
        var numbers = steps.Where(step => !GoesAlone(step)).Select(step => step.Number).Distinct().ToList();
        var ofContacts = steps.Where(step => step.Of == MailAspect.Contact).ToList();
        var contacts = ofContacts.Select(step => step.Number).ToList();
        // Numbers only grow, so a contact learnt of since one of them was asked for has a higher one.
        var since = ofContacts.Count == 0 ? int.MaxValue : ofContacts.Min(step => step.OperationNumber);
        return new Held(
            await db.Folders.Where(f => f.MailboxId == mailbox.Id).ToDictionaryAsync(f => f.Id, ct),
            numbers.Count == 0
                ? []
                : await db.Messages.Where(m => m.MailboxId == mailbox.Id && numbers.Contains(m.Number)).ToDictionaryAsync(m => m.Number, ct),
            ofContacts.Count == 0
                ? []
                : await db.Contacts
                    .Where(c => c.MailboxId == mailbox.Id && c.LeftAt == null && (contacts.Contains(c.Number) || c.Number > since))
                    .ToDictionaryAsync(c => c.Number, ct));
    }

    private MailDbContext For(Mailbox mailbox) => store.For(new Account(mailbox.TenantId, mailbox.UserId));

    // The mailbox as it is kept, for what some steps are about.
    private sealed record Held(
        IReadOnlyDictionary<int, Folder> Folders, IReadOnlyDictionary<int, Message> Messages, IReadOnlyDictionary<int, Contact> Contacts)
    {
        private Folder? Deleted => Folders.Values.FirstOrDefault(folder => folder.Role == MailFolderRole.Deleted);

        // As it is now: still to be made, made, or neither.
        public MailStepState StandingOf(OperationStep step)
        {
            if (step.Of == MailAspect.Contact)
            {
                var now = Contacts.GetValueOrDefault(step.Number)?.Text;
                return MadeBy(step) is not null ? MailStepState.Done
                    : now == step.TextWas ? MailStepState.Waiting
                    : now == step.TextBecomes ? MailStepState.Done
                    : now is null ? MailStepState.Gone
                    : MailStepState.ChangedSince;
            }

            if (!IsHere(step))
            {
                return MailStepState.Gone;
            }

            var (isAsItWas, isMade) = step.Of == MailAspect.Name
                ? (Folders[step.Number].Name == step.TextWas, Folders[step.Number].Name == step.TextBecomes)
                : (ValueOf(step) == step.Was, ValueOf(step) == step.Becomes);
            return isAsItWas ? MailStepState.Waiting : isMade ? MailStepState.Done : MailStepState.ChangedSince;
        }

        // The contact a step that makes one made, where nobody said that it did: one of that name learnt of since, whatever
        // Outlook made of the rest of it.
        public Contact? MadeBy(OperationStep step) =>
            step is { Of: MailAspect.Contact, TextWas: null, TextBecomes: { } text }
                ? Contacts.Values.FirstOrDefault(contact =>
                    contact.Number > step.OperationNumber && ContactParts.LabelOf(ContactFile.Kept(contact.Text)) == ContactParts.LabelOf(ContactFile.Kept(text)))
                : null;

        public bool IsWithoutADestination(OperationStep step) =>
            step.Of is MailAspect.Folder or MailAspect.Parent
            && (step.Becomes == MailStep.NotMade ? Deleted is null : step.Becomes != MailStep.AtTheTop && !Folders.ContainsKey(step.Becomes));

        public MailChange ChangeOf(OperationStep step) => step.Of switch
        {
            MailAspect.Folder => new MailChange.Move(Messages[step.Number].ProviderId, Folders[step.Becomes].ProviderId),
            MailAspect.Read => new MailChange.Mark(Messages[step.Number].ProviderId, IsRead: step.Becomes != 0, IsFlagged: null),
            MailAspect.Flagged => new MailChange.Mark(Messages[step.Number].ProviderId, IsRead: null, IsFlagged: step.Becomes != 0),
            MailAspect.Parent => new MailChange.MoveFolder(Folders[step.Number].ProviderId, ParentOf(step)),
            MailAspect.Contact => ChangeOf(step, Contacts.GetValueOrDefault(step.Number)?.ProviderId ?? ""),
            _ => new MailChange.RenameFolder(Folders[step.Number].ProviderId, step.TextBecomes!)
        };

        private static MailChange.OfContact ChangeOf(OperationStep step, string id) => new(
            id, step.TextWas is { } was ? ContactFile.Kept(was, id) : null, step.TextBecomes is { } becomes ? ContactFile.Kept(becomes, id) : null);

        public void Lay(OperationStep step)
        {
            if (!IsHere(step, orLeft: true))
            {
                return;
            }

            switch (step.Of)
            {
                case MailAspect.Folder:
                    var message = Messages[step.Number];
                    (message.FolderId, message.LeftAt, message.IsDoubted) = (step.Becomes, null, false);
                    break;
                case MailAspect.Read:
                    Messages[step.Number].IsRead = step.Becomes != 0;
                    break;
                case MailAspect.Flagged:
                    Messages[step.Number].IsFlagged = step.Becomes != 0;
                    break;
                case MailAspect.Parent:
                    Folders[step.Number].ParentId = ParentOf(step);
                    break;
                case MailAspect.Name:
                    Folders[step.Number].Name = step.TextBecomes!;
                    break;
            }
        }

        private bool IsHere(OperationStep step, bool orLeft = false) => IsOfAFolder(step)
            ? Folders.ContainsKey(step.Number)
            : Messages.GetValueOrDefault(step.Number) is { } message && (orLeft || message.FolderId is not null);

        private string? ParentOf(OperationStep step) => step.Becomes switch
        {
            MailStep.AtTheTop => null,
            MailStep.NotMade => Deleted!.ProviderId,
            var folder => Folders[folder].ProviderId
        };

        private int? ValueOf(OperationStep step) => step.Of switch
        {
            MailAspect.Folder => Messages[step.Number].FolderId,
            MailAspect.Read => Messages[step.Number].IsRead ? 1 : 0,
            MailAspect.Flagged => Messages[step.Number].IsFlagged ? 1 : 0,
            MailAspect.Parent => Folders.Values.FirstOrDefault(folder => folder.ProviderId == Folders[step.Number].ParentId) switch
            {
                null => MailStep.AtTheTop,
                { Role: MailFolderRole.Deleted } when step.Was == MailStep.NotMade || step.Becomes == MailStep.NotMade => MailStep.NotMade,
                var parent => parent.Id
            },
            _ => throw new ArgumentOutOfRangeException(nameof(step), step.Of, "Unknown aspect")
        };
    }
}

public sealed record ClaimedStep(int Place, MailChange Change);
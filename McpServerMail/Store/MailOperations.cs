using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Microsoft.EntityFrameworkCore;

namespace McpServerMail.Store;

// What is done to a mailbox's messages from here: what was where, and how far it got. A step is written as asked before its
// provider is, and as done, on the message too, once it says so. Everything that writes is called where the mailbox's turn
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
            Steps = [.. steps.Select(step => new OperationStep { Number = step.Number, Of = step.Of, Was = step.Was, Becomes = step.Becomes })]
        });
        await db.SaveChangesAsync(ct);
        return number;
    }

    // The next of its steps to ask for. One whose message is not as the step has it is left alone, and asked for by nobody.
    // Empty once none waits.
    public async Task<IReadOnlyList<ClaimedStep>> ClaimAsync(Mailbox mailbox, int operation, int most, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var folders = await db.Folders.Where(f => f.MailboxId == mailbox.Id).ToDictionaryAsync(f => f.Id, f => f.ProviderId, ct);
        while (true)
        {
            var steps = await db.Steps
                .Where(s => s.MailboxId == mailbox.Id && s.OperationNumber == operation && s.State == MailStepState.Waiting)
                .OrderBy(s => s.Number).ThenBy(s => s.Of)
                .Take(most)
                .ToListAsync(ct);
            if (steps.Count == 0)
            {
                return [];
            }

            var messages = await MessagesOfAsync(db, mailbox, steps, ct);
            // Each row's own state, with nothing to select.
            foreach (var step in steps)
            {
                step.State = StandingOf(step, messages.GetValueOrDefault(step.Number)) switch
                {
                    MailStepState.Waiting when step.Of == MailAspect.Folder && !folders.ContainsKey(step.Becomes) => MailStepState.FolderGone,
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
                return [.. claimed.Select(step => new ClaimedStep(step.Number, step.Of, ChangeOf(step, messages[step.Number].ProviderId, folders)))];
            }
        }
    }

    // What came of the steps asked for, and each message as it is since.
    public async Task KeepAsync(
        Mailbox mailbox, int operation, IReadOnlyList<ClaimedStep> asked, IReadOnlyList<MailChanged> answers, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var numbers = asked.Select(step => step.Number).ToList();
        var steps = await db.Steps
            .Where(s => s.MailboxId == mailbox.Id && s.OperationNumber == operation && numbers.Contains(s.Number))
            .ToDictionaryAsync(s => (s.Number, s.Of), ct);
        var messages = await MessagesOfAsync(db, mailbox, steps.Values, ct);
        foreach (var (claimed, answer) in asked.Zip(answers))
        {
            var step = steps[(claimed.Number, claimed.Of)];
            step.State = answer switch
            {
                MailChanged.Done => MailStepState.Done,
                MailChanged.MessageGone => MailStepState.MessageGone,
                MailChanged.FolderGone => MailStepState.FolderGone,
                MailChanged.NotYet => MailStepState.Waiting,
                MailChanged.Refused => MailStepState.Refused,
                _ => MailStepState.Asked
            };
            if (messages.GetValueOrDefault(step.Number) is not { } message)
            {
                continue;
            }

            switch (step.State)
            {
                case MailStepState.Done:
                    Lay(step, message);
                    break;
                case MailStepState.MessageGone:
                    (message.FolderId, message.LeftAt) = (null, clock.GetUtcNow());
                    break;
            }
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task EndAsync(Mailbox mailbox, int operation, MailStop? stop, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var now = clock.GetUtcNow();
        await db.Operations.Where(o => o.MailboxId == mailbox.Id && o.Number == operation).ExecuteUpdateAsync(
            set => set.SetProperty(o => o.EndedAt, now).SetProperty(o => o.StoppedBy, stop), ct);
    }

    // The mailbox is, as of that moment, as it is here: what was asked for before it, and never answered, was made or was not.
    public async Task SettleAsync(Mailbox mailbox, DateTimeOffset asOf, CancellationToken ct)
    {
        await using var db = For(mailbox);
        var steps = await db.Steps
            .Where(s => s.MailboxId == mailbox.Id && s.State == MailStepState.Asked && s.Operation.AskedAt < asOf)
            .ToListAsync(ct);
        if (steps.Count == 0)
        {
            return;
        }

        var messages = await MessagesOfAsync(db, mailbox, steps, ct);
        foreach (var step in steps)
        {
            step.State = StandingOf(step, messages.GetValueOrDefault(step.Number));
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
            .OrderBy(s => s.Number).ThenBy(s => s.Of)
            .Select(s => new MailStep(s.Number, s.Of, s.Was, s.Becomes) { State = s.State })
            .ToListAsync(ct);
    }

    private static async Task<Dictionary<int, Message>> MessagesOfAsync(
        MailDbContext db, Mailbox mailbox, IEnumerable<OperationStep> steps, CancellationToken ct)
    {
        var numbers = steps.Select(step => step.Number).Distinct().ToList();
        return await db.Messages.Where(m => m.MailboxId == mailbox.Id && numbers.Contains(m.Number)).ToDictionaryAsync(m => m.Number, ct);
    }

    // As its message is now: still to be made, made, or neither.
    private static MailStepState StandingOf(OperationStep step, Message? message) => message switch
    {
        null or { FolderId: null } => MailStepState.MessageGone,
        _ => ValueOf(step.Of, message) is var value && value == step.Was ? MailStepState.Waiting
            : value == step.Becomes ? MailStepState.Done
            : MailStepState.ChangedSince
    };

    private static int? ValueOf(MailAspect of, Message message) => of switch
    {
        MailAspect.Folder => message.FolderId,
        MailAspect.Read => message.IsRead ? 1 : 0,
        MailAspect.Flagged => message.IsFlagged ? 1 : 0,
        _ => throw new ArgumentOutOfRangeException(nameof(of), of, "Unknown aspect of a message")
    };

    private static void Lay(OperationStep step, Message message)
    {
        switch (step.Of)
        {
            case MailAspect.Folder:
                (message.FolderId, message.LeftAt, message.IsDoubted) = (step.Becomes, null, false);
                break;
            case MailAspect.Read:
                message.IsRead = step.Becomes != 0;
                break;
            case MailAspect.Flagged:
                message.IsFlagged = step.Becomes != 0;
                break;
        }
    }

    private static MailChange ChangeOf(OperationStep step, string message, IReadOnlyDictionary<int, string> folders) => step.Of switch
    {
        MailAspect.Folder => new MailChange.Move(message, folders[step.Becomes]),
        MailAspect.Read => new MailChange.Mark(message, IsRead: step.Becomes != 0, IsFlagged: null),
        _ => new MailChange.Mark(message, IsRead: null, IsFlagged: step.Becomes != 0)
    };

    private MailDbContext For(Mailbox mailbox) => store.For(new Account(mailbox.TenantId, mailbox.UserId));
}

public sealed record ClaimedStep(int Number, MailAspect Of, MailChange Change);
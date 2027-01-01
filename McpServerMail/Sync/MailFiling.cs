using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Exceptions;
using Domain.Tools.Mail;
using Domain.Tools.Mail.Filing;
using McpServerMail.Settings;
using McpServerMail.Store;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpServerMail.Sync;

// Makes the changes a person asks for, some hundreds at a time, whoever still waits for them. One that this server's end
// cut short is not gone on with: it says how far it got, and asking for the same again does the rest.
//
// A log line here names a mailbox by its link and counts, as MailUpkeep's do.
public sealed class MailFiling(
    MailOperations operations, IMailIndex index, MailUpkeep upkeep, MailContactBook contacts, FilingSettings settings, TimeProvider clock,
    ILogger<MailFiling> logger)
    : IMailFiling, IHostedService, IDisposable
{
    // Longer than an instant is kept to, so that what is read next is known to come after what was asked.
    private static readonly TimeSpan _aMoment = TimeSpan.FromSeconds(1.1);

    private readonly ConcurrentDictionary<(string Mailbox, int Operation), Course> _going = new();
    private readonly CancellationTokenSource _ending = new();

    public int MostMessages => settings.MostMessages;

    public TimeSpan Kept => settings.Kept;

    public Task<MailOperation?> BeginAsync(
        Account owner, string mailboxId, string what, IReadOnlyList<MailStep> steps, TimeSpan? within, CancellationToken ct) =>
        BeginAsync(owner, mailboxId, what, steps,
            (number, course, until) => UntilItEndsAsync(owner, mailboxId, number, steps, course, until), within, ct);

    public Task<MailOperation?> MakeFoldersAsync(
        Account owner, string mailboxId, string what, int under, IReadOnlyList<string> names, TimeSpan? within, CancellationToken ct) =>
        BeginAsync(owner, mailboxId, what, [],
            (number, course, until) => MakeAsync(owner, mailboxId, number, under, names, course, until), within, ct);

    public async Task<MailUndoing> UndoAsync(
        Account owner, string mailboxId, IReadOnlyCollection<int> operationNumbers, TimeSpan? within, CancellationToken ct)
    {
        var until = clock.GetUtcNow() + Patience(within);
        using var patience = new CancellationTokenSource(Patience(within), clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(patience.Token, ct);
        try
        {
            // What goes on would do again what is put back.
            await Task.WhenAll(operationNumbers.Select(number => StopAsync(owner, mailboxId, number, either.Token)));
            // What its person has moved since is left where they put it.
            if (!await upkeep.ReadAnewAsync(owner, mailboxId, either.Token))
            {
                return new MailUndoing.NotRead();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new MailUndoing.NotRead();
        }

        var newestFirst = operationNumbers.OrderDescending().ToList();
        var done = await Task.WhenAll(newestFirst.Select(number => operations.StepsAsync(owner, mailboxId, number, ct)));
        if (done.Any(steps => steps.Any(step => step.Contact is not null)))
        {
            if (!await contacts.ReadAnewAsync(owner, mailboxId, ct))
            {
                return new MailUndoing.NotRead();
            }

            done = await Task.WhenAll(newestFirst.Select(number => operations.StepsAsync(owner, mailboxId, number, ct)));
        }

        if (done.Any(steps => steps.Any(step => step.State == MailStepState.Asked)))
        {
            return new MailUndoing.NotRead();
        }

        var back = MailUndo.Of(done, new MailTree(await index.FoldersAsync(owner, mailboxId, ct)));
        var what = $"undo {string.Join(' ', newestFirst.Select(MailNames.OperationOf))}";
        return back.Count == 0 ? new MailUndoing.NothingWasDone()
            : await BeginAsync(owner, mailboxId, what, back, until - clock.GetUtcNow(), ct) is { } begun ? new MailUndoing.Begun(begun)
            : new MailUndoing.NotLinked();
    }

    public Task<IReadOnlyList<MailOperation>> OperationsAsync(Account owner, string mailboxId, CancellationToken ct) =>
        operations.OperationsAsync(owner, mailboxId, ct);

    public Task<IReadOnlyList<MailStep>> StepsAsync(Account owner, string mailboxId, int operation, CancellationToken ct) =>
        operations.StepsAsync(owner, mailboxId, operation, ct);

    public Task StartAsync(CancellationToken cancellationToken) => operations.EndThoseLeftAsync(cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _ending.CancelAsync();
        await Task.WhenAll(_going.Values.Select(course => course.Ended)).WaitAsync(cancellationToken);
    }

    public void Dispose() => _ending.Dispose();

    // `work` answers what stopped it, or null where it came to its end.
    private async Task<MailOperation?> BeginAsync(
        Account owner, string mailboxId, string what, IReadOnlyList<MailStep> steps, Func<int, Course, CancellationToken, Task<MailStop?>> work,
        TimeSpan? within, CancellationToken ct)
    {
        var number = 0;
        if (!await upkeep.InTurnAsync(owner, mailboxId, async (mailbox, _) =>
                number = await operations.BeginAsync(mailbox, what, steps, ct), ct))
        {
            return null;
        }

        // Known to be going on before it goes, so whoever stops it waits for its end.
        var course = new Course();
        var going = new Task<Task>(() => GoAsync(owner, mailboxId, number, stopped => work(number, course, stopped)));
        course.Ended = going.Unwrap();
        _going[(mailboxId, number)] = course;
        going.Start(TaskScheduler.Default);
        try
        {
            await course.Ended.WaitAsync(Patience(within), clock, ct);
        }
        catch (TimeoutException)
        {
        }

        return (await operations.OperationsAsync(owner, mailboxId, ct)).FirstOrDefault(operation => operation.Number == number);
    }

    private TimeSpan Patience(TimeSpan? asked) =>
        asked is not { } within || within > settings.AnswerWithin ? settings.AnswerWithin
        : within > TimeSpan.Zero ? within
        : TimeSpan.Zero;

    // After what it is asking just now.
    private async Task StopAsync(Account owner, string mailboxId, int operation, CancellationToken ct)
    {
        // Another person's is among none of theirs.
        if (_going.TryGetValue((mailboxId, operation), out var course)
            && (await operations.OperationsAsync(owner, mailboxId, ct)).Any(one => one.Number == operation))
        {
            course.IsToStop = true;
            await course.Ended.WaitAsync(ct);
        }
    }

    private async Task GoAsync(Account owner, string mailboxId, int operation, Func<CancellationToken, Task<MailStop?>> work)
    {
        var ct = _ending.Token;
        try
        {
            var stop = await work(ct);
            await upkeep.InTurnAsync(owner, mailboxId, (mailbox, _) => operations.EndAsync(mailbox, operation, stop, ct), ct);
            if (stop is not null)
            {
                logger.LogInformation("An operation on mailbox {Mailbox} stopped before its end: {Reason}", mailboxId, stop);
            }
        }
        // This server ends, and says so of the operation when it next begins.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An operation on mailbox {Mailbox} failed", mailboxId);
            await upkeep.InTurnAsync(owner, mailboxId,
                (mailbox, _) => operations.EndAsync(mailbox, operation, MailStop.Failed, ct), ct);
        }
        finally
        {
            _going.TryRemove((mailboxId, operation), out _);
        }
    }

    // Null once nothing is left to ask.
    private async Task<MailStop?> UntilItEndsAsync(
        Account owner, string mailboxId, int operation, IReadOnlyList<MailStep> steps, Course course, CancellationToken ct)
    {
        for (var inVain = 0; inVain <= settings.Tries;)
        {
            if (course.IsToStop)
            {
                return MailStop.Asked;
            }

            try
            {
                var answers = await AskAsync(owner, mailboxId, operation, ct);
                if (answers.Count > 0)
                {
                    inVain = answers.All(answer => answer is MailChanged.NotYet or MailChanged.Unsure) ? inVain + 1 : 0;
                    if (answers.Contains(MailChanged.FolderGone))
                    {
                        // Known here too, the rest are not asked for one by one.
                        await upkeep.ReadAnewAsync(owner, mailboxId, ct);
                    }

                    continue;
                }

                if ((await operations.StepsAsync(owner, mailboxId, operation, ct)).All(step => step.State != MailStepState.Asked))
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is MailboxRefusedException or NoMailboxException)
            {
                return MailStop.SignInEnded;
            }
            catch (Exception ex) when (ex is MailUnavailableException or AccountsUnavailableException)
            {
                logger.LogWarning("An operation on mailbox {Mailbox} could not go on, and is tried again: {Reason}", mailboxId, ex.Message);
            }

            // Whether what was asked for was made, the mailbox itself says.
            inVain++;
            await Task.Delay(_aMoment, clock, ct);
            await (steps.Any(step => step.Contact is not null)
                ? contacts.ReadAnewAsync(owner, mailboxId, ct)
                : upkeep.ReadAnewAsync(owner, mailboxId, ct));
        }

        return MailStop.ProviderAway;
    }

    // Each in the one made before it.
    private async Task<MailStop?> MakeAsync(
        Account owner, string mailboxId, int operation, int under, IReadOnlyList<string> names, Course course, CancellationToken ct)
    {
        foreach (var name in names)
        {
            if (course.IsToStop)
            {
                return MailStop.Asked;
            }

            try
            {
                var isMade = false;
                await upkeep.InTurnAsync(owner, mailboxId, async (mailbox, provider) =>
                {
                    var parent = (await index.FoldersAsync(owner, mailboxId, ct)).FirstOrDefault(folder => folder.Id == under)?.ProviderId;
                    if ((parent is not null || under == MailStep.AtTheTop) && await MakeAsync(provider, parent, name, ct) is { } made)
                    {
                        under = await operations.MadeAsync(mailbox, operation, made, under, ct);
                        isMade = true;
                    }
                }, ct);
                if (!isMade)
                {
                    return MailStop.Refused;
                }
            }
            catch (Exception ex) when (ex is MailboxRefusedException or NoMailboxException)
            {
                return MailStop.SignInEnded;
            }
            catch (Exception ex) when (ex is MailUnavailableException or AccountsUnavailableException)
            {
                logger.LogWarning("An operation on mailbox {Mailbox} could not go on: {Reason}", mailboxId, ex.Message);
                return MailStop.ProviderAway;
            }
        }

        return null;
    }

    // One whose answer was lost is looked for before it is taken for not made: asked for again it would be refused.
    private static async Task<MailFolder?> MakeAsync(IMailProvider provider, string? parent, string name, CancellationToken ct)
    {
        try
        {
            return await provider.MakeFolderAsync(parent, name, ct);
        }
        catch (MailUnavailableException)
        {
            var folders = await provider.FoldersAsync(ct);
            if (folders.FirstOrDefault(folder => folder.Name == name
                                                 && (parent is null ? folders.All(other => other.Id != folder.ParentId) : folder.ParentId == parent))
                is not { } made)
            {
                throw;
            }

            return made;
        }
    }

    private async Task<IReadOnlyList<MailChanged>> AskAsync(Account owner, string mailboxId, int operation, CancellationToken ct)
    {
        IReadOnlyList<MailChanged> answers = [];
        await upkeep.InTurnAsync(owner, mailboxId, async (mailbox, provider) =>
        {
            var claimed = await operations.ClaimAsync(mailbox, operation, settings.AtOnce, ct);
            if (claimed is [{ Change: MailChange.OfContact change } step])
            {
                var answer = await ChangeAsync(provider.Contacts!, change, ct);
                await operations.KeepAsync(mailbox, operation, step, answer, ct);
                answers = [answer.End == ChangeEnd.NotNow ? MailChanged.NotYet : MailChanged.Done];
            }
            else if (claimed.Count > 0)
            {
                answers = await provider.ChangeAsync([.. claimed.Select(step => step.Change)], ct);
                await operations.KeepAsync(mailbox, operation, claimed, answers, ct);
            }
        }, ct);
        return answers;
    }

    private static Task<ContactAnswer> ChangeAsync(IMailContacts contacts, MailChange.OfContact change, CancellationToken ct) => change switch
    {
        { Becomes: null } => contacts.RemoveAsync(change.Id, ct),
        { Was: { } was } => contacts.ChangeAsync(was, change.Becomes, ct),
        _ => contacts.MakeAsync(change.Becomes, ct)
    };

    private sealed class Course
    {
        public Task Ended { get; set; } = Task.CompletedTask;

        public volatile bool IsToStop;
    }
}
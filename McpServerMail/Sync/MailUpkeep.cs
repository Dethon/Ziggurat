using System.Collections.Concurrent;
using System.Threading.Channels;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Mail;
using Domain.Exceptions;
using McpServerMail.Settings;
using McpServerMail.Store;
using Microsoft.Extensions.Logging;

namespace McpServerMail.Sync;

// Keeps the index as the mailboxes are linked and as they are: each new one copied a page at a time, newest first across all
// its folders, so it can be used meanwhile and goes on where it stopped after a restart; and what happened in one since,
// read when its person asks and every so often when nobody does.
//
// A log line here names a mailbox by its link and counts, and nothing a person or a sender wrote.
public sealed class MailUpkeep(
    ILinkedMailboxes accounts, IMailProviders providers, MailIndexWriter index, MailOperations operations, UpkeepSettings settings,
    FilingSettings filing, TimeProvider clock, ILogger<MailUpkeep> logger) : IMailUpkeep, IDisposable
{
    private readonly SemaphoreSlim _listing = new(1, 1);
    private readonly SemaphoreSlim _passing = new(settings.MailboxesAtOnce, settings.MailboxesAtOnce);
    private readonly Channel<bool> _wanted =
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<string, Course> _courses = new(StringComparer.Ordinal);
    private DateTimeOffset _listedAt = DateTimeOffset.MinValue;

    public async Task<IReadOnlyDictionary<string, MailTrouble>> FreshenAsync(Account owner, CancellationToken ct)
    {
        await ListAsync(settings.LinkedAge, ct);
        var theirs = (await index.MailboxesAsync(ct))
            .Where(mailbox => mailbox.TenantId == owner.TenantId && mailbox.UserId == owner.UserId && MayBeAsked(mailbox))
            .Select(mailbox => (Mailbox: mailbox, Course: CourseOf(mailbox)))
            .Select(at => (at.Mailbox, at.Course, Refresh: IsDue(at.Mailbox, at.Course, settings.AskedAge)
                ? RefreshAsync(at.Mailbox, at.Course)
                : at.Course.UnderWay))
            .ToList();
        try
        {
            // The work goes on for whoever asks next, however long this question may wait for it. One that has outlasted
            // a question's patience already is not waited for again.
            await Task.WhenAll(theirs.Where(at => clock.GetUtcNow() - at.Course.TriedAt < settings.AnswerWithin).Select(at => at.Refresh))
                .WaitAsync(settings.AnswerWithin, clock, ct);
        }
        catch (TimeoutException)
        {
        }

        if (theirs.Any(at => at.Mailbox.BegunAt is null))
        {
            _wanted.Writer.TryWrite(true);
        }

        return theirs
            .Select(at => (at.Mailbox.LinkId, Trouble: at.Course.Trouble ?? (at.Refresh.IsCompleted ? null : MailTrouble.Behind)))
            .Where(at => at.Trouble is not null)
            .ToDictionary(at => at.LinkId, at => at.Trouble!.Value);
    }

    // The mailbox as it is from now on, however lately it was read, waited for to its end. False where it could not be read.
    public async Task<bool> ReadAnewAsync(Account owner, string mailboxId, CancellationToken ct)
    {
        if (await TheirsAsync(owner, mailboxId, ct) is not { } known || !MayBeAsked(known))
        {
            return false;
        }

        var course = CourseOf(known);
        // One on its way may have passed over what changed since it began.
        await course.UnderWay.WaitAsync(ct);
        if (await TheirsAsync(owner, mailboxId, ct) is not { } mailbox)
        {
            return false;
        }

        await RefreshAsync(mailbox, course).WaitAsync(ct);
        return course.Trouble is null;
    }

    // Everything linked anywhere gone over: the list, then every first copy to its end, but one already on its way, and
    // every mailbox nobody asked about for a while.
    public async Task PassAsync(CancellationToken ct)
    {
        await ListAsync(TimeSpan.Zero, ct);
        await index.ForgetLeftAsync(clock.GetUtcNow() - settings.LeftKept, ct);
        await operations.ForgetAsync(clock.GetUtcNow() - filing.Kept, ct);
        await Task.WhenAll((await index.MailboxesAsync(ct)).Where(MayBeAsked).Select(mailbox => GoOverAsync(mailbox, ct)));
    }

    // A change made here: nothing its provider says of the mailbox is read or written meanwhile. False where this person has
    // no such mailbox.
    public async Task<bool> InTurnAsync(Account owner, string mailboxId, Func<Mailbox, IMailProvider, Task> work, CancellationToken ct)
    {
        return await TheirsAsync(owner, mailboxId, ct) is { } known && await InTurnAsync(known, CourseOf(known), work, ct);
    }

    // Until somebody asked about a mailbox nothing was known of, or the time is up.
    public async Task WantedAsync(CancellationToken ct)
    {
        using var due = new CancellationTokenSource(settings.Every, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(due.Token, ct);
        try
        {
            await _wanted.Reader.ReadAsync(either.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
    }

    public void Dispose()
    {
        _listing.Dispose();
        _passing.Dispose();
    }

    private async Task<Mailbox?> TheirsAsync(Account owner, string mailboxId, CancellationToken ct) =>
        (await index.MailboxesAsync(ct))
        .FirstOrDefault(mailbox => mailbox.LinkId == mailboxId && mailbox.TenantId == owner.TenantId && mailbox.UserId == owner.UserId);

    private async Task ListAsync(TimeSpan age, CancellationToken ct)
    {
        await _listing.WaitAsync(ct);
        try
        {
            if (!IsOlder(_listedAt, age))
            {
                return;
            }

            await index.KeepLinkedAsync(await accounts.AllAsync(ct), ct);
            _listedAt = clock.GetUtcNow();
        }
        catch (AccountsUnavailableException ex)
        {
            logger.LogWarning("The linked mailboxes could not be listed, so those known stand: {Reason}", ex.Message);
        }
        finally
        {
            _listing.Release();
        }
    }

    private async Task GoOverAsync(Mailbox mailbox, CancellationToken ct)
    {
        var course = CourseOf(mailbox);
        if (!course.TryGoOver())
        {
            return;
        }

        try
        {
            await _passing.WaitAsync(ct);
            try
            {
                var isDue = IsDue(mailbox, course, settings.UnaskedAge);
                await (mailbox.RefreshedAt is not null && isDue ? RefreshAsync(mailbox, course)
                    // An account with no mailbox is not asked for one every minute, in case it comes to have one.
                    : course.Trouble != MailTrouble.NoMailbox || isDue ? CopyAsync(mailbox, course, ct)
                    : Task.CompletedTask);
            }
            finally
            {
                _passing.Release();
            }
        }
        finally
        {
            course.GoneOver();
        }
    }

    // Its first copy, to its end. A folder made since is copied so too, where a refresh did not come to its end.
    private async Task CopyAsync(Mailbox mailbox, Course course, CancellationToken ct)
    {
        // Nothing to ask, so nothing learnt of whether it can be asked.
        if (mailbox.RefreshedAt is not null && await index.NextToCopyAsync(mailbox, ct) is null)
        {
            return;
        }

        await GuardedAsync(mailbox, course, async () =>
        {
            var again = new HashSet<int>();
            while (await StepAsync(mailbox, course, again, ct))
            {
            }
        }, ct);
    }

    // One at a time, whoever asked: the second to ask waits for the first's.
    private Task RefreshAsync(Mailbox mailbox, Course course) =>
        course.Refreshing(clock.GetUtcNow(), () => GuardedAsync(mailbox, course, async () =>
        {
            var again = new HashSet<int>();
            if (mailbox.BegunAt is not null)
            {
                await CatchUpAsync(mailbox, course, again, CancellationToken.None);
            }
            // Its folders and the first page of the first, which is what a person asking just after linking it is answered from.
            else if (await StepAsync(mailbox, course, again, CancellationToken.None))
            {
                await StepAsync(mailbox, course, again, CancellationToken.None);
            }
        }, CancellationToken.None));

    // Its folders as they are now, and in each what happened since it was last read, a page of every one at a time.
    private async Task CatchUpAsync(Mailbox known, Course course, HashSet<int> again, CancellationToken ct)
    {
        var began = clock.GetUtcNow();
        var isCopied = false;
        IReadOnlyList<int> left = [];
        await InTurnAsync(known, course, async (mailbox, provider) =>
        {
            isCopied = await index.NextToCopyAsync(mailbox, ct) is null;
            await index.KeepFoldersAsync(mailbox, await provider.FoldersAsync(ct), ct);
            // Until its first copy is whole, the folders it has not come to the end of are that copy's.
            left = [.. (await index.FoldersAsync(mailbox, ct)).Where(folder => isCopied || folder.IsCopied).Select(folder => folder.Id)];
        }, ct);
        while (left.Count > 0)
        {
            var asked = left;
            left = [];
            await InTurnAsync(known, course, async (mailbox, provider) =>
            {
                var folders = (await index.FoldersAsync(mailbox, ct)).Where(folder => asked.Contains(folder.Id)).ToList();
                var answers = await provider.ChangesAsync([.. folders.Select(CursorOf)], ct);
                var more = new List<int>();
                foreach (var (folder, answer) in folders.Zip(answers))
                {
                    if (await KeepAsync(mailbox, provider, folder, answer, again, ct))
                    {
                        more.Add(folder.Id);
                    }
                }

                left = more;
            }, ct);
        }

        if (isCopied)
        {
            await InTurnAsync(known, course, async (mailbox, _) =>
            {
                await index.RefreshedAsync(mailbox, began, ct);
                await operations.SettleAsync(mailbox, began, ct);
            }, ct);
        }
    }

    // One question to the provider, and its answer kept. False once nothing is left to copy.
    private async Task<bool> StepAsync(Mailbox known, Course course, HashSet<int> again, CancellationToken ct)
    {
        var isLeft = false;
        await InTurnAsync(known, course, async (mailbox, provider) =>
        {
            if (mailbox.BegunAt is not { } begun)
            {
                await index.KeepFoldersAsync(mailbox, await provider.FoldersAsync(ct), ct);
                isLeft = true;
            }
            else if (await index.NextToCopyAsync(mailbox, ct) is { } folder)
            {
                var answer = (await provider.ChangesAsync([CursorOf(folder)], ct))[0];
                await KeepAsync(mailbox, provider, folder, answer, again, ct);
                isLeft = true;
            }
            else if (mailbox.RefreshedAt is null)
            {
                // What was copied first is as old as the copy.
                await index.RefreshedAsync(mailbox, begun, ct);
            }
        }, ct);
        return isLeft;
    }

    // Whether there is more of the folder to ask for.
    private async Task<bool> KeepAsync(
        Mailbox mailbox, IMailProvider provider, Folder folder, FolderAnswer answer, HashSet<int> again, CancellationToken ct)
    {
        switch (answer)
        {
            case FolderAnswer.Changed(var changes):
                await index.KeepAsync(folder, mailbox, changes, ct);
                return changes.More;
            case FolderAnswer.CursorLost:
                await index.ReadAgainAsync(folder, mailbox, ct);
                return again.Add(folder.Id)
                    ? true
                    : throw new MailUnavailableException("a folder's cursor was lost twice in one go");
            default:
                var folders = await provider.FoldersAsync(ct);
                await index.KeepFoldersAsync(mailbox, folders, ct);
                return folders.Any(f => f.Id == folder.ProviderId)
                    ? throw new MailUnavailableException("a folder is listed and cannot be opened")
                    : false;
        }
    }

    // The mailbox as it is kept now, written by nobody else meanwhile. Unlinked since (false), there is nothing to keep an
    // answer in.
    private async Task<bool> InTurnAsync(Mailbox known, Course course, Func<Mailbox, IMailProvider, Task> work, CancellationToken ct)
    {
        await course.Turn.WaitAsync(ct);
        try
        {
            if ((await index.MailboxesAsync(ct)).FirstOrDefault(mailbox => mailbox.Id == known.Id) is { } mailbox)
            {
                await work(mailbox, providers.Open(LinkOf(mailbox)));
                return true;
            }

            return false;
        }
        finally
        {
            course.Turn.Release();
        }
    }

    // What goes amiss with one mailbox ends this go at it and no other's; the next goes on from where it stopped.
    private async Task GuardedAsync(Mailbox mailbox, Course course, Func<Task> work, CancellationToken ct)
    {
        try
        {
            await work();
            course.Trouble = null;
        }
        catch (NoMailboxException)
        {
            (course.Trouble, course.TriedAt) = (MailTrouble.NoMailbox, clock.GetUtcNow());
            logger.LogWarning("The account linked as mailbox {Mailbox} has no mailbox", mailbox.LinkId);
        }
        catch (MailUnavailableException ex)
        {
            course.Trouble = MailTrouble.Behind;
            logger.LogWarning("Mailbox {Mailbox} could not be read, and is tried again: {Reason}", mailbox.LinkId, ex.Message);
        }
        catch (Exception ex) when (ex is MailboxRefusedException or AccountsUnavailableException)
        {
            course.Trouble = MailTrouble.Behind;
            logger.LogWarning("Mailbox {Mailbox} could not be opened: {Reason}", mailbox.LinkId, ex.Message);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            course.Trouble = MailTrouble.Behind;
            logger.LogError(ex, "Mailbox {Mailbox} could not be kept", mailbox.LinkId);
        }
    }

    private static bool MayBeAsked(Mailbox mailbox) => mailbox is { Ended: false, Stopped: false };

    // By when it was last tried too, so a provider that is away is not asked at every question.
    private bool IsDue(Mailbox mailbox, Course course, TimeSpan age) =>
        IsOlder(new[] { mailbox.RefreshedAt ?? DateTimeOffset.MinValue, course.TriedAt }.Max(), age);

    // A time still to come is of before the clock was set back, and nobody knows how old.
    private bool IsOlder(DateTimeOffset at, TimeSpan age) => clock.GetUtcNow() - at is var passed && (passed < TimeSpan.Zero || passed >= age);

    private Course CourseOf(Mailbox mailbox) => _courses.GetOrAdd(mailbox.LinkId, _ => new Course());

    private static FolderCursor CursorOf(Folder folder) => new(folder.ProviderId, folder.Cursor);

    private static LinkedMailbox LinkOf(Mailbox mailbox) =>
        new(mailbox.LinkId, mailbox.TenantId, mailbox.UserId, mailbox.Provider, mailbox.Address, mailbox.Ended, mailbox.Stopped);

    // How keeping one mailbox goes, while this server runs.
    private sealed class Course
    {
        private readonly Lock _gate = new();
        private Task _refreshing = Task.CompletedTask;
        private int _isGoneOver;

        // Its index is written, and its provider asked, by one at a time.
        public SemaphoreSlim Turn { get; } = new(1, 1);

        public DateTimeOffset TriedAt { get; set; } = DateTimeOffset.MinValue;

        // Of the last go at it.
        public MailTrouble? Trouble { get; set; }

        // The last refresh begun, ended or not.
        public Task UnderWay
        {
            get
            {
                lock (_gate)
                {
                    return _refreshing;
                }
            }
        }

        public Task Refreshing(DateTimeOffset now, Func<Task> begin)
        {
            lock (_gate)
            {
                if (_refreshing.IsCompleted)
                {
                    (TriedAt, _refreshing) = (now, Task.Run(begin));
                }

                return _refreshing;
            }
        }

        public bool TryGoOver() => Interlocked.Exchange(ref _isGoneOver, 1) == 0;

        public void GoneOver() => Interlocked.Exchange(ref _isGoneOver, 0);
    }
}
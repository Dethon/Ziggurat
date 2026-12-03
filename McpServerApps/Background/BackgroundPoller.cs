using System.Security.Cryptography;
using System.Text;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Metrics;
using Infrastructure.Metrics;
using McpServerApps.Notifications;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Background;

// Works through the background runs that are due, one at a time (the apps runner takes one, and refuses
// another) and households sharing its time (WaitingRuns): each app's script, for each person who turned its
// notifications on. What has come due is looked for again before each, so nobody waits out a backlog that
// was there first. A run none of which could be run (a runner that is busy or away) stays where it was, and
// is tried again at the next poll.
//
// When a run is due is worked out, not kept: every app and person has a place of their own in the
// interval (NextAfter), so runs are spread over it, still are after a restart, and none bunch up when the
// server was down or a run was long. A due run is one, however many of its times went by while it waited
// or was under way, and its next is the first time still to come. One whose script keeps running out of time
// waits for longer (RunPaces).
public sealed class BackgroundPoller(
    BuiltAppStore store, NotificationChoices choices, BackgroundRuns runs, RunnerTurns turns, AppsSettings settings, TimeProvider clock,
    ILogger<BackgroundPoller> logger, IMetricsPublisher? metrics = null) : BackgroundService
{
    // With the wait each was planned by: another, and it is planned again.
    private readonly Dictionary<RunSubject, (TimeSpan Wait, TimeSpan Every, DateTimeOffset Next)> _next = [];
    private readonly WaitingRuns _waiting = new();
    private readonly RunPaces _paces = new();
    private readonly IMetricsPublisher _metrics = metrics ?? NoOpMetricsPublisher.Instance;

    // When due runs were last looked for, or looking began. Whoever is first seen now came since then, so
    // theirs are planned from there: from now, a time of theirs just gone by would cost a whole interval.
    private DateTimeOffset _looked = clock.GetUtcNow();

    // Each app's served background by its commit, since reading one asks git.
    private readonly Dictionary<string, (string Commit, AppBackground? Background)> _served = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await Task.Delay(settings.Background.Poll, clock, stoppingToken);
                await LookAsync(stoppingToken);
                while (_waiting.Next is not null && await RunNextAsync(stoppingToken))
                {
                    await LookAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Looking for the background runs that are due failed; looking again at the next poll");
            }
        }
    }

    // The next run, as it is once the runner is ours: a check's may go ahead of it first (RunnerTurns).
    private async Task<bool> RunNextAsync(CancellationToken ct)
    {
        using var turn = await turns.ForTheTimerAsync(ct);
        if (_waiting.Next is not { } run)
        {
            return false;
        }

        var began = clock.GetTimestamp();
        if (!await RunAsync(run, began, ct))
        {
            return false;
        }

        _waiting.Ran(run, clock.GetElapsedTime(began));
        return true;
    }

    // False while none of it could be run. A run judged to be no run is over, and so is one that failed.
    private async Task<bool> RunAsync(WaitingRun run, long began, CancellationToken ct)
    {
        var late = clock.GetUtcNow() - run.Due;
        try
        {
            switch (await runs.RunAsync(run.App, run.Subject.Person, ct))
            {
                case BackgroundRun.StillToMake:
                    return false;
                case BackgroundRun.Made { End: var end, Commit: var commit }:
                    _paces.Ended(run.Subject, commit, end);
                    _metrics.ForHousehold(run.Subject.Household).Publish(new BackgroundRunEvent
                    {
                        App = $"{run.App.Slug}-{run.App.Id}",
                        Outcome = end.Outcome,
                        DurationMs = (long)clock.GetElapsedTime(began).TotalMilliseconds,
                        DelayMs = (long)late.TotalMilliseconds
                    });
                    break;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Its type alone: what failed may hold what the run read.
            logger.LogError("A background run of app {App} failed here: {Failure}", run.App.Id, ex.GetType().Name);
        }

        if (late > run.Wait)
        {
            // The app alone, never whose run it was.
            logger.LogWarning("A background run of app {App} started later than its whole interval", run.App.Id);
        }

        return true;
    }

    private async Task LookAsync(CancellationToken ct)
    {
        var (since, now) = (_looked, clock.GetUtcNow());
        _looked = now;
        foreach (var household in store.Households())
        {
            if (await ReadAsync(() => store.ListAsync(household, ct), household, ct) is not { } apps)
            {
                continue;
            }

            Forget(subject => subject.Household == household && apps.All(app => app.Id != subject.App));
            foreach (var app in apps)
            {
                if (await ReadAsync(() => DueForAsync(app, ct), app.Id, ct) is not { } due)
                {
                    continue;
                }

                Forget(subject => subject.App == app.Id && !due.People.Contains(subject.Person));
                foreach (var person in due.People)
                {
                    var subject = new RunSubject(household, app.Id, person);
                    var wait = _paces.WaitOf(subject, app.PublishedCommit, due.Every);
                    var next = _next.TryGetValue(subject, out var planned) && planned.Wait == wait && planned.Every == due.Every
                        ? planned.Next
                        : NextAfter(since, wait, due.Every, subject);
                    if (next <= now)
                    {
                        _waiting.Add(new WaitingRun(subject, app, next, wait));
                        next = NextAfter(now, wait, due.Every, subject);
                    }

                    logger.LogDebug("A background run of app {App} is next due at {Next}", app.Id, next);

                    _next[subject] = (wait, due.Every, next);
                }
            }
        }

        _waiting.Looked();
    }

    private sealed record DueFor(TimeSpan Every, IReadOnlyList<Account> People);

    private async Task<DueFor> DueForAsync(BuiltApp app, CancellationToken ct)
    {
        if (!File.Exists(store.ChoicesFile(app)))
        {
            return new DueFor(TimeSpan.Zero, []);
        }

        if (await ServedAsync(app, ct) is not { EveryMinutes: var every })
        {
            logger.LogDebug("App {App} has notifications on and serves nothing that runs in the background", app.Id);
            return new DueFor(TimeSpan.Zero, []);
        }

        return new DueFor(TimeSpan.FromMinutes(every), await choices.PeopleAsync(app, ct));
    }

    // One household's or app's unreadable files stop nobody else's runs, and lose nothing planned of its own:
    // null, and its times stay as they were.
    private async Task<T?> ReadAsync<T>(Func<Task<T>> read, string what, CancellationToken ct) where T : class
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError("What runs in the background of {What} could not be read: {Failure}", what, ex.GetType().Name);
            return null;
        }
    }

    private void Forget(Func<RunSubject, bool> gone)
    {
        _waiting.Forget(gone);
        _paces.Forget(gone);
        foreach (var subject in _next.Keys.Where(gone).ToList())
        {
            _next.Remove(subject);
        }
    }

    private async Task<AppBackground?> ServedAsync(BuiltApp app, CancellationToken ct)
    {
        if (app.PublishedCommit is not { } commit)
        {
            return null;
        }

        if (!_served.TryGetValue(app.Id, out var served) || served.Commit != commit)
        {
            _served[app.Id] = served = (commit, (await store.PublishedManifestAsync(app, ct))?.Background);
        }

        return served.Background;
    }

    // The first of this subject's own times after now: the interval's, moved by a place in it that is
    // always the same for this app and person; and where it waits longer than its interval, the first once
    // the rest of that has gone by, so those slowed stay spread too.
    private static DateTimeOffset NextAfter(DateTimeOffset from, TimeSpan wait, TimeSpan every, RunSubject subject)
    {
        var now = from + (wait - every);
        var interval = (long)every.TotalSeconds;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{subject.App}\n{subject.Person.TenantId}\n{subject.Person.UserId}"));
        var place = (long)(BitConverter.ToUInt64(hash) % (ulong)interval);
        var seconds = now.ToUnixTimeSeconds();
        return DateTimeOffset.FromUnixTimeSeconds(seconds - (seconds - place) % interval + interval);
    }
}
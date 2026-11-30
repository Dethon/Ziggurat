using System.Security.Cryptography;
using System.Text;
using Domain.Apps;
using Domain.DTOs.Channel;
using McpServerApps.Notifications;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Background;

// Works through the background runs that are due, one at a time (the apps runner takes one, and refuses
// another) and households in turn (WaitingRuns): each app's script, for each person who turned its
// notifications on. What has come due is looked for again before each, so nobody waits out a backlog that
// was there first. A run none of which could be run (a runner that is busy or away) stays where it was, and
// is tried again at the next poll.
//
// When a run is due is worked out, not kept: every app and person has a place of their own in the
// interval (NextAfter), so runs are spread over it, still are after a restart, and none bunch up when the
// server was down or a run was long. A due run is one, however many of its times went by while it waited
// or was under way, and its next is the first time still to come.
public sealed class BackgroundPoller(
    BuiltAppStore store, NotificationDevices devices, BackgroundRuns runs, RunnerTurns turns, AppsSettings settings, TimeProvider clock,
    ILogger<BackgroundPoller> logger) : BackgroundService
{
    private readonly Dictionary<RunSubject, (int EveryMinutes, DateTimeOffset Next)> _next = [];
    private readonly WaitingRuns _waiting = new();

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
        if (_waiting.Next is not { } run || !await RunAsync(run, ct))
        {
            return false;
        }

        _waiting.Ran(run);
        return true;
    }

    // False while none of it could be run. A run judged to be no run is over, and so is one that failed.
    private async Task<bool> RunAsync(WaitingRun run, CancellationToken ct)
    {
        var late = clock.GetUtcNow() - run.Due;
        try
        {
            if (!await runs.RunAsync(run.App, run.Subject.Person, ct))
            {
                return false;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Its type alone: what failed may hold what the run read.
            logger.LogError("A background run of app {App} failed here: {Failure}", run.App.Id, ex.GetType().Name);
        }

        if (late > run.Every)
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
                if (await ReadAsync(() => ScheduledAsync(app, ct), app.Id, ct) is not { } scheduled)
                {
                    continue;
                }

                Forget(subject => subject.App == app.Id && !scheduled.People.Contains(subject.Person));
                foreach (var person in scheduled.People)
                {
                    var subject = new RunSubject(household, app.Id, person);
                    var next = _next.TryGetValue(subject, out var planned) && planned.EveryMinutes == scheduled.EveryMinutes
                        ? planned.Next
                        : NextAfter(since, scheduled.EveryMinutes, subject);
                    if (next <= now)
                    {
                        _waiting.Add(new WaitingRun(subject, app, next, TimeSpan.FromMinutes(scheduled.EveryMinutes)));
                        next = NextAfter(now, scheduled.EveryMinutes, subject);
                    }

                    _next[subject] = (scheduled.EveryMinutes, next);
                }
            }
        }
    }

    private sealed record Scheduled(int EveryMinutes, IReadOnlyList<Account> People);

    private async Task<Scheduled> ScheduledAsync(BuiltApp app, CancellationToken ct) =>
        File.Exists(store.DevicesFile(app)) && await ServedAsync(app, ct) is { EveryMinutes: var every }
            ? new Scheduled(every, await devices.PeopleAsync(app, ct))
            : new Scheduled(0, []);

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
    // always the same for this app and person.
    private static DateTimeOffset NextAfter(DateTimeOffset now, int everyMinutes, RunSubject subject)
    {
        var interval = everyMinutes * 60L;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{subject.App}\n{subject.Person.TenantId}\n{subject.Person.UserId}"));
        var place = (long)(BitConverter.ToUInt64(hash) % (ulong)interval);
        var seconds = now.ToUnixTimeSeconds();
        return DateTimeOffset.FromUnixTimeSeconds(seconds - (seconds - place) % interval + interval);
    }
}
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
// another): each app's script, for each person who turned its notifications on.
//
// When a run is due is worked out, not kept: every app and person has a place of their own in the
// interval (NextAfter), so runs are spread over it, still are after a restart, and none bunch up when the
// server was down or a run was long. A due run is one, however many of its times went by while it waited,
// and its next is the first time still to come.
public sealed class BackgroundPoller(
    BuiltAppStore store, NotificationDevices devices, BackgroundRuns runs, AppsSettings settings, TimeProvider clock,
    ILogger<BackgroundPoller> logger) : BackgroundService
{
    private readonly record struct Subject(string Household, string App, Account Person);

    private readonly Dictionary<Subject, (int EveryMinutes, DateTimeOffset Next)> _next = [];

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
                foreach (var (app, person) in await DueAsync(stoppingToken))
                {
                    await RunAsync(app, person, stoppingToken);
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

    private async Task RunAsync(BuiltApp app, Account person, CancellationToken ct)
    {
        try
        {
            await runs.RunAsync(app, person, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Its type alone: what failed may hold what the run read.
            logger.LogError("A background run of app {App} failed here: {Failure}", app.Id, ex.GetType().Name);
        }
    }

    private async Task<IReadOnlyList<(BuiltApp App, Account Person)>> DueAsync(CancellationToken ct)
    {
        var (since, now) = (_looked, clock.GetUtcNow());
        _looked = now;
        var due = new List<(BuiltApp App, Account Person)>();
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
                    var subject = new Subject(household, app.Id, person);
                    var next = _next.TryGetValue(subject, out var planned) && planned.EveryMinutes == scheduled.EveryMinutes
                        ? planned.Next
                        : NextAfter(since, scheduled.EveryMinutes, subject);
                    if (next <= now)
                    {
                        due.Add((app, person));
                        next = NextAfter(now, scheduled.EveryMinutes, subject);
                    }

                    _next[subject] = (scheduled.EveryMinutes, next);
                }
            }
        }

        return due;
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

    private void Forget(Func<Subject, bool> gone)
    {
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
    private static DateTimeOffset NextAfter(DateTimeOffset now, int everyMinutes, Subject subject)
    {
        var interval = everyMinutes * 60L;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{subject.App}\n{subject.Person.TenantId}\n{subject.Person.UserId}"));
        var place = (long)(BitConverter.ToUInt64(hash) % (ulong)interval);
        var seconds = now.ToUnixTimeSeconds();
        return DateTimeOffset.FromUnixTimeSeconds(seconds - (seconds - place) % interval + interval);
    }
}
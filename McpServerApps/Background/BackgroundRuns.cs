using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs.Channel;
using McpServerApps.Notifications;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using McpServerApps.ViewerSettings;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Background;

// One run of an app's background script for one person who turned its notifications on, judged as it
// starts and on nothing kept (AppStandings): on whichever of the sessions their WebChat devices are on
// still stands (so with none there is no run), what has ended going as it does when they are told
// something (AppNotifier). The served commit's script runs, under the manifest as this person is granted
// it, so a run reaches what their page would and no more.
//
// Every call it makes is answered for that person (BackgroundCalls): a notification is to them alone and
// judged again as it is sent (AppNotifier), and what the script remembers is kept once the run has ended as
// it should.
public sealed class BackgroundRuns(
    NotificationChoices choices, WebChatDevices devices, BackgroundStates states, AppStandings standings, ScriptRunner runner,
    BackgroundCalls calls, AppNotifier notifier, ViewerSettingsStore picked, AccessEndings endings,
    BackgroundErrors errors, AppsSettings settings, ILogger<BackgroundRuns> logger)
{
    public async Task<BackgroundRun> RunAsync(BuiltApp app, Account person, CancellationToken ct)
    {
        using var state = states.Open(app, person);
        if (await StandingAsync(app, person, ct) is not { Opening: { App: var now, Served: var served }, Proof: var proof })
        {
            return new BackgroundRun.None();
        }

        if (served.Manifest.Background is not { Script: var path })
        {
            logger.LogDebug("A background run of app {App} is none: what it serves runs nothing in the background", app.Id);
            return new BackgroundRun.None();
        }

        var limit = settings.Background.MaxScriptBytes;
        if (AppBackground.ReadScript(path, await served.RepositoryFileAsync(path, limit + 1, ct), limit)
            is not AppScriptRead.Read { Text: var script })
        {
            logger.LogWarning("App {App} serves no background script that can be run", now.Id);
            return new BackgroundRun.None();
        }

        var caller = new ScriptCaller(now, person, served, proof)
        {
            State = state.Value,
            Settings = running => picked.ReadAsync(now, person, preview: false, running),
            Notify = (notification, running) => NotifyAsync(now, person, notification, running)
        };
        var end = await runner.RunAsync(
            ScriptLibrary.With(script), (name, args, running) => calls.AnswerAsync(caller, name, args, running), ct);
        if (end.Outcome != ScriptEnd.Done)
        {
            // How, never what: the script's error and console hold what it read.
            logger.LogInformation("A background run of app {App} ended as {Outcome}", now.Id, end.Outcome);
        }

        if (end.NeverRan)
        {
            return new BackgroundRun.StillToMake();
        }

        try
        {
            await (end.Outcome == ScriptEnd.Done ? state.KeepAsync(ct) : errors.RecordAsync(now, person, path, script, end, ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // It ran all the same. Its type alone: what could not be kept may hold what the run read.
            logger.LogError("What a background run of app {App} came to could not be kept: {Failure}", now.Id, ex.GetType().Name);
        }

        return new BackgroundRun.Made(end, now.PublishedCommit);
    }

    // The first of their sessions that stands. One that is over is passed over and its devices removed; one
    // nobody can speak for now is no reason to try the next, since what stops it stops them all.
    private async Task<AppStanding.Stands?> StandingAsync(BuiltApp app, Account person, CancellationToken ct)
    {
        if (!await choices.IsOnAsync(app, person, ct))
        {
            logger.LogDebug("A background run of app {App} is none: its notifications are not on", app.Id);
            return null;
        }

        if (await devices.OfAsync(person, ct) is not { } theirs)
        {
            return null;
        }

        if (theirs.Count == 0)
        {
            logger.LogDebug("A background run of app {App} is none: there is no device to tell", app.Id);
        }

        foreach (var onSession in theirs.GroupBy(device => device.SessionId))
        {
            switch (await standings.OfAsync(app, person, onSession.Key, ct))
            {
                case AppStanding.Stands stands:
                    return stands;
                case AppStanding.SessionOver:
                    await devices.ForgetAsync(person, [.. onSession], ct);
                    break;
                case AppStanding.AccessOver:
                    await endings.EndAsync(app, person, ct);
                    return null;
                default:
                    // Nothing else says so: the run counts as this turn's, and the next comes an interval on.
                    logger.LogInformation("A background run of app {App} cannot be made now; it waits for its next turn", app.Id);
                    return null;
            }
        }

        return null;
    }

    private async Task<ScriptAnswer> NotifyAsync(BuiltApp app, Account person, AppNotification notification, CancellationToken ct)
    {
        var came = await notifier.SendAsync(app, person, notification, settings.Background.PushTimeout, ct);
        ScriptAnswer answer = came switch
        {
            NotificationOutcome.Told { Devices: var told } => new ScriptAnswer.Value(new JsonObject { ["devices"] = told }),
            NotificationOutcome.Capped { Limit: var limit, FreesAt: var freesAt } =>
                new ScriptAnswer.Refused(AppNotifications.Capped(limit, freesAt)),
            NotificationOutcome.Off => new ScriptAnswer.Refused(AppNotifications.Off),
            NotificationOutcome.NoDevice => new ScriptAnswer.Refused(AppNotifications.NoDevice),
            _ => new ScriptAnswer.Refused(AppNotifications.NotNow)
        };
        return answer with { Stalled = came.Stalled };
    }
}

// What making one run came to.
public abstract record BackgroundRun
{
    // The commit's script was run, however it ended.
    public sealed record Made(ScriptEnd End, string? Commit) : BackgroundRun;

    // There was none to make: nobody to run it for now, or nothing to run.
    public sealed record None : BackgroundRun;

    // None of the script could be run.
    public sealed record StillToMake : BackgroundRun;
}
using System.Net;
using Domain.Apps;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Push;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using McpServerApps.ViewerSettings;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Notifications;

// Tells one person who turned this app's notifications on, on the devices they have WebChat's on, and
// nobody else: whoever asks names the person they already act for, never a recipient or a device.
//
// Every send is judged afresh, on nothing kept (AppStandings), each device on its own session, after it is
// asked for and before anything leaves. Losing the app ends what it keeps of them (AccessEndings), and a session
// that is over takes its devices out of WebChat's store, as WebChat itself would. What cannot be said now is
// sent nothing and left as it was. Judging takes its time, so both are then read again: what was turned
// off, removed or taken over meanwhile is not told.
//
// It counts toward the person's day with the app once it is to be sent to somebody, so what is not
// accepted costs nothing, and what every push service then refuses still counts.
//
// **Once any push has begun, what they came to is always said**, whoever stopped waiting meanwhile: a script that
// was not told it had notified would do so again at each run. Each has its own time, and one out of it, or cut
// off, was not taken, as far as anybody here knows: a push service that took it and answered late has told them.
//
// Nothing of a notification, nor a device's endpoint, goes into a log: an exception's words may hold either.
public sealed class AppNotifier(
    NotificationChoices choices, AccessEndings endings, WebChatDevices devices, NotificationCounts counts, AppStandings standings,
    AppsSettings settings, TimeProvider clock, ILogger<AppNotifier> logger, IPushMessageSender? push = null)
{
    public bool Available => settings.WebPush.IsConfigured && devices.Available;

    public async Task<NotificationOutcome> SendAsync(
        BuiltApp app, Account person, AppNotification notification, TimeSpan eachPush, CancellationToken ct)
    {
        if (push is null || !await choices.IsOnAsync(app, person, ct))
        {
            return new NotificationOutcome.Off();
        }

        if (await devices.OfAsync(person, ct) is not { } theirs)
        {
            return new NotificationOutcome.NotNow();
        }

        var judged = await Task.WhenAll(theirs.GroupBy(device => device.SessionId).Select(async onSession =>
            (Devices: onSession.ToList(), Standing: await standings.OfAsync(app, person, onSession.Key, ct))));
        if (judged.Any(j => j.Standing is AppStanding.AccessOver))
        {
            await endings.EndAsync(app, person, ct);
            return new NotificationOutcome.Off();
        }

        await devices.ForgetAsync(
            person, [.. judged.Where(j => j.Standing is AppStanding.SessionOver).SelectMany(j => j.Devices)], ct);

        if (!await choices.IsOnAsync(app, person, ct))
        {
            return new NotificationOutcome.Off();
        }

        if (await devices.OfAsync(person, ct) is not { } now)
        {
            return new NotificationOutcome.NotNow();
        }

        var standing = judged.Where(j => j.Standing is AppStanding.Stands).ToList();
        var telling = now.Intersect(standing.SelectMany(j => j.Devices)).ToList();
        if (telling.Count == 0)
        {
            return now.Count == 0 ? new NotificationOutcome.NoDevice() : new NotificationOutcome.NotNow();
        }

        switch (await counts.TryCountAsync(app, person, settings.Notifications.PerViewerPerDay, ct))
        {
            case NotificationCount.Capped { Limit: var limit, FreesAt: var freesAt }:
                return new NotificationOutcome.Capped(limit, freesAt);
            case NotificationCount.Gone:
                return new NotificationOutcome.Off();
        }

        var opening = judged.Select(j => j.Standing).OfType<AppStanding.Stands>().First().Opening;
        var payload = notification.Pushed(
            app.Id, opening.Served.Manifest.Name, BuiltAppId.Link(opening.App.Slug, app.Id, settings.AppsDomain));
        var pushed = await Task.WhenAll(telling.Select(async device => (Device: device, Came: await PushAsync(app, device, payload, eachPush, ct))));
        var gone = pushed.Where(p => p.Came == Pushed.Gone).Select(p => p.Device).ToList();
        await devices.ForgetAsync(person, gone, CancellationToken.None);
        NotificationOutcome came = pushed.Count(p => p.Came == Pushed.Taken) switch
        {
            > 0 and var told => new NotificationOutcome.Told(told),
            _ => gone.Count == now.Count ? new NotificationOutcome.NoDevice() : new NotificationOutcome.NotNow()
        };
        return came with { Stalled = pushed.Any(p => p.Came == Pushed.OutOfTime) };
    }

    private enum Pushed
    {
        Taken,
        Gone,
        OutOfTime,
        Failed
    }

    private async Task<Pushed> PushAsync(
        BuiltApp app, WebChatDevice device, string payload, TimeSpan eachPush, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(eachPush, clock);
        using var pushing = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await push!.SendAsync(device.Kept.Endpoint, device.Kept.P256dh, device.Kept.Auth, payload, ct: pushing.Token);
            return Pushed.Taken;
        }
        catch (WebPushSendException ex) when (ex.StatusCode is HttpStatusCode.Gone)
        {
            return Pushed.Gone;
        }
        catch (Exception ex)
        {
            logger.LogWarning("A push for app {App} was not taken: {Failure}", app.Id,
                ex is WebPushSendException { StatusCode: var status } ? $"answered {(int)status}" : ex.GetType().Name);
            return ex is OperationCanceledException && limit.IsCancellationRequested ? Pushed.OutOfTime : Pushed.Failed;
        }
    }
}

// What sending a notification came to.
public abstract record NotificationOutcome
{
    // A device's push service did not answer in the time it had.
    public bool Stalled { get; init; }

    // How many devices took it.
    public sealed record Told(int Devices) : NotificationOutcome;

    // They have not turned this app's on, or may no longer open it.
    public sealed record Off : NotificationOutcome;

    // They have, and WebChat's are on on none of their devices.
    public sealed record NoDevice : NotificationOutcome;

    // They are told somewhere, and nothing could be told now.
    public sealed record NotNow : NotificationOutcome;

    // Their day with this app is spent. FreesAt: when it may tell them again, null for never.
    public sealed record Capped(int Limit, DateTimeOffset? FreesAt) : NotificationOutcome;
}
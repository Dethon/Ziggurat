using System.Net;
using Domain.Apps;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Push;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Notifications;

// Tells one person, on the devices they turned this app's notifications on for, and nobody else: whoever
// asks names the person they already act for, never a recipient.
//
// Every send is judged afresh, on nothing kept (AppStandings), each device on its own session, after it is
// asked for and before anything leaves. What has ended takes its devices with it: a session its own, the
// person's access to the app all of theirs, the push service's word the one it named. What cannot be
// said now is sent nothing and left on.
//
// It counts toward the person's day with the app once it is to be sent to somebody, so what is not
// accepted costs nothing, and what every push service then refuses still counts.
//
// Nothing of a notification, nor a device's endpoint, goes into a log: an exception's words may hold either.
public sealed class AppNotifier(
    NotificationDevices devices, NotificationCounts counts, AppStandings standings, AppsSettings settings,
    ILogger<AppNotifier> logger, IPushMessageSender? push = null)
{
    public async Task<NotificationOutcome> SendAsync(
        BuiltApp app, Account person, AppNotification notification, CancellationToken ct)
    {
        var theirs = push is null ? [] : await devices.OfAsync(app, person, ct);
        var judged = await Task.WhenAll(theirs.GroupBy(device => device.SessionId).Select(async onSession =>
            (Devices: onSession.ToList(), Standing: await standings.OfAsync(app, person, onSession.Key, ct))));

        IReadOnlyList<NotificationDevice> over = judged.Any(j => j.Standing is AppStanding.AccessOver)
            ? theirs
            : [.. judged.Where(j => j.Standing is AppStanding.SessionOver).SelectMany(j => j.Devices)];
        await devices.ForgetAsync(app, over, ct);
        var left = theirs.Except(over).ToList();
        var telling = judged.Where(j => j.Standing is AppStanding.Stands).SelectMany(j => j.Devices).Intersect(left).ToList();
        if (telling.Count == 0)
        {
            return left.Count == 0 ? new NotificationOutcome.NoDevice() : new NotificationOutcome.NotNow();
        }

        switch (await counts.TryCountAsync(app, person, settings.Notifications.PerViewerPerDay, ct))
        {
            case NotificationCount.Capped { Limit: var limit, FreesAt: var freesAt }:
                return new NotificationOutcome.Capped(limit, freesAt);
            case NotificationCount.Gone:
                return new NotificationOutcome.NoDevice();
        }

        var payload = notification.Payload();
        var pushed = await Task.WhenAll(telling.Select(async device => (Device: device, Came: await PushAsync(app, device, payload, ct))));
        var gone = pushed.Where(p => p.Came == Pushed.Gone).Select(p => p.Device).ToList();
        await devices.ForgetAsync(app, gone, ct);
        return pushed.Count(p => p.Came == Pushed.Taken) switch
        {
            > 0 and var told => new NotificationOutcome.Told(told),
            _ => gone.Count == left.Count ? new NotificationOutcome.NoDevice() : new NotificationOutcome.NotNow()
        };
    }

    private enum Pushed
    {
        Taken,
        Gone,
        Failed
    }

    private async Task<Pushed> PushAsync(BuiltApp app, NotificationDevice device, string payload, CancellationToken ct)
    {
        try
        {
            await push!.SendAsync(device.Endpoint, device.P256dh, device.Auth, payload, ct);
            return Pushed.Taken;
        }
        catch (WebPushSendException ex) when (ex.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
        {
            return Pushed.Gone;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("A push for app {App} was not taken: {Failure}", app.Id,
                ex is WebPushSendException { StatusCode: var status } ? $"answered {(int)status}" : ex.GetType().Name);
            return Pushed.Failed;
        }
    }
}

// What sending a notification came to.
public abstract record NotificationOutcome
{
    // How many devices took it.
    public sealed record Told(int Devices) : NotificationOutcome;

    // Notifications are on for none of their devices.
    public sealed record NoDevice : NotificationOutcome;

    // They are on somewhere, and nothing could be told now.
    public sealed record NotNow : NotificationOutcome;

    // Their day with this app is spent. FreesAt: when it may tell them again, null for never.
    public sealed record Capped(int Limit, DateTimeOffset? FreesAt) : NotificationOutcome;
}
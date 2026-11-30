using Domain.Apps;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Push;
using McpServerApps.Serving;
using McpServerApps.Store;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Notifications;

// Tells one person, on the devices they turned this app's notifications on for, and nobody else: whoever
// asks names the person they already act for, never a recipient.
//
// Every send is judged afresh, on nothing kept: each device's own session must still stand for that person
// (SessionRenewals), and on that session's assertion they must be able to open the published app, with its
// approval read (AppAccess, held to more than a page is: an approval not read sends nothing, the author's
// own included). What cannot be checked is not sent.
//
// Nothing of a notification, nor a device's endpoint, goes into a log: an exception's words may hold either.
public sealed class AppNotifier(
    NotificationDevices devices, SessionRenewals sessions, AppAccess access, ILogger<AppNotifier> logger,
    IPushMessageSender? push = null)
{
    // How many devices took it, or null when there was none to tell.
    public async Task<int?> SendAsync(BuiltApp app, Account person, AppNotification notification, CancellationToken ct)
    {
        var theirs = await devices.OfAsync(app, person, ct);
        if (theirs.Count == 0 || push is null)
        {
            return null;
        }

        var payload = notification.Payload();
        var told = await Task.WhenAll(theirs.GroupBy(device => device.SessionId)
            .Select(async onSession => await MayBeToldAsync(app, person, onSession.Key, ct)
                ? (await Task.WhenAll(onSession.Select(device => PushAsync(app, device, payload, ct)))).Count(took => took)
                : 0));
        return told.Sum();
    }

    private async Task<bool> MayBeToldAsync(BuiltApp app, Account person, string sessionId, CancellationToken ct) =>
        await sessions.RenewAsync(person, sessionId, ct) is SessionRenewal.Live { Assertion: var assertion }
        && await access.OfAsync(person, new ViewerProof.Assertion(assertion, sessionId), new AppOrigin(app.Id, Preview: false), ct)
            is AppOpening.Open { Approval: ApprovalReading.Settled };

    private async Task<bool> PushAsync(BuiltApp app, NotificationDevice device, string payload, CancellationToken ct)
    {
        try
        {
            await push!.SendAsync(device.Endpoint, device.P256dh, device.Auth, payload, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("A push for app {App} was not taken: {Failure}", app.Id,
                ex is WebPushSendException { StatusCode: var status } ? $"answered {(int)status}" : ex.GetType().Name);
            return false;
        }
    }
}
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using McpServerApps.Egress;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Notifications;

// A page's word about its viewer's notifications, once AppPages has settled who they are and that they may
// open the app. They are the published app's: on the preview nothing is turned on or sent.
public sealed class NotificationRequests(
    NotificationDevices devices, AppNotifier notifier, PublicDialler dialler, AppsSettings settings, TimeProvider clock)
{
    // One broken loop is one app session, whatever it would send.
    private readonly SessionMinutes _sent = new(clock, settings.Notifications.PerSessionPerMinute);

    private sealed record Nothing;

    private sealed record Device(string Endpoint);

    private sealed record MaybeDevice(string? Endpoint = null);

    private sealed record Subscription(string Endpoint, string P256dh, string Auth);

    // Longer than any push service's endpoint.
    private const int MaxEndpoint = 2048;

    internal async Task<OriginAnswer> AnswerAsync(
        string operation, HttpRequest request, BuiltApp app, AppSession session, CancellationToken ct)
    {
        if (session.Proof is not ViewerProof.Assertion { SessionId: var sessionId })
        {
            return Refused(ToolError.PermissionDenied(
                "A check turns no notifications on and sends none.", "Open the published app to use them."));
        }

        if (session.Origin.Preview && operation != AppNotifications.Operations.Status)
        {
            return Refused(ToolError.Result(ToolError.Codes.UnsupportedOperation,
                "Notifications work once the app is published, not on its preview.", "Publish it, then open the published app."));
        }

        if (!settings.WebPush.IsConfigured && operation != AppNotifications.Operations.Status)
        {
            return Refused(ToolError.Result(ToolError.Codes.UnsupportedOperation,
                "This deployment sends no notifications.", "Show the app without them."));
        }

        if (operation == AppNotifications.Operations.Notify && !_sent.Admitted(request.Cookies[AppSessions.CookieName] ?? ""))
        {
            return OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppNotifications.TooOften(_sent.Limit));
        }

        return operation switch
        {
            AppNotifications.Operations.Status => await ReadAsync<MaybeDevice>(request, ct) is { } asked
                ? await StatusAsync(app, session, asked.Endpoint, ct)
                : Malformed("status takes { endpoint } or {}."),
            AppNotifications.Operations.Prepare => await ReadAsync<Nothing>(request, ct) is not null
                ? Ok(new JsonObject { ["publicKey"] = settings.WebPush.PublicKey })
                : Malformed("prepare takes {}."),
            AppNotifications.Operations.Enable => await ReadAsync<Subscription>(request, ct) is { } made
                ? await EnableAsync(app, session, sessionId, made, ct)
                : Malformed("enable takes { endpoint, p256dh, auth }."),
            AppNotifications.Operations.Disable => await ReadAsync<Device>(request, ct) is { } device
                ? await DisableAsync(app, session, device.Endpoint, ct)
                : Malformed("disable takes { endpoint }."),
            _ => await ReadAsync<AppNotification>(request, ct) is { } notification
                ? await NotifyAsync(app, session, notification, ct)
                : Malformed("a notification is { title, body, path, tag }, its title required.")
        };
    }

    private async Task<OriginAnswer> StatusAsync(BuiltApp app, AppSession session, string? endpoint, CancellationToken ct)
    {
        var available = settings.WebPush.IsConfigured && !session.Origin.Preview;
        var on = available && endpoint is not null
                           && (await devices.OfAsync(app, session.Person, ct)).Any(device => device.Endpoint == endpoint);
        return Ok(new JsonObject { ["available"] = available, ["on"] = on });
    }

    private async Task<OriginAnswer> EnableAsync(
        BuiltApp app, AppSession session, string sessionId, Subscription made, CancellationToken ct)
    {
        if (EndpointHost(made.Endpoint) is not { } host || !IsPoint(made.P256dh) || Bytes(made.Auth)?.Length != 16)
        {
            return Malformed("That is no subscription a browser's push service makes.");
        }

        switch (await dialler.JudgeAsync(host, ct))
        {
            case Judged.NotPublic:
                return Malformed("A push service is at a public address.");
            case Judged.Unresolved:
                return OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, ToolError.TransientDependency(
                    "The browser's push service could not be found just now, so notifications are still off.",
                    "Turn them on again in a moment."));
        }

        var device = new NotificationDevice(
            session.Person.TenantId, session.Person.UserId, made.Endpoint, made.P256dh, made.Auth, sessionId);
        var most = settings.Notifications.DevicesPerViewer;
        return await devices.SaveAsync(app, device, most, ct) switch
        {
            DeviceSaved.Saved => Ok(new JsonObject { ["on"] = true }),
            DeviceSaved.Full => Refused(ToolError.Result(ToolError.Codes.QuotaExceeded,
                $"This app's notifications are already on for {most} devices of this person's, its limit.",
                "Show that they can be turned off on another device first.")),
            _ => Gone()
        };
    }

    private async Task<OriginAnswer> DisableAsync(BuiltApp app, AppSession session, string endpoint, CancellationToken ct) =>
        await devices.RemoveAsync(app, session.Person, endpoint, ct) ? Ok(new JsonObject { ["on"] = false }) : Gone();

    private async Task<OriginAnswer> NotifyAsync(
        BuiltApp app, AppSession session, AppNotification notification, CancellationToken ct)
    {
        if (notification.Problems().ToList() is { Count: > 0 } problems)
        {
            return Malformed(string.Join(" ", problems));
        }

        return await notifier.SendAsync(app, session.Person, notification, ct) switch
        {
            NotificationOutcome.Told { Devices: var told } => Ok(new JsonObject { ["devices"] = told }),
            NotificationOutcome.Capped { Limit: var limit, FreesAt: var freesAt } =>
                OriginAnswer.Json(StatusCodes.Status429TooManyRequests, AppNotifications.Capped(limit, freesAt)),
            NotificationOutcome.NoDevice => Refused(AppNotifications.NoDevice),
            _ => OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, AppNotifications.NotNow)
        };
    }

    private static async Task<T?> ReadAsync<T>(HttpRequest request, CancellationToken ct) where T : class
    {
        if (await AppPages.BodyAsync(request, AppNotifications.MaxBodyBytes, ct) is not { } body)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, AppNotifications.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? EndpointHost(string endpoint) =>
        endpoint.Length <= MaxEndpoint && Uri.TryCreate(endpoint, UriKind.Absolute, out var address)
                                       && address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0
            ? address.IdnHost
            : null;

    // A P-256 point, uncompressed.
    private static bool IsPoint(string key) => Bytes(key) is { Length: 65 } and [0x04, ..];

    private static byte[]? Bytes(string base64Url)
    {
        try
        {
            return System.Buffers.Text.Base64Url.DecodeFromChars(base64Url);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static OriginAnswer Ok(JsonObject answer) => OriginAnswer.Json(StatusCodes.Status200OK, answer);

    private static OriginAnswer Refused(ToolErrorResult error) =>
        OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity, error);

    private static OriginAnswer Malformed(string why) =>
        OriginAnswer.Envelope(StatusCodes.Status400BadRequest, ToolError.Result(ToolError.Codes.InvalidArgument, why));

    private static OriginAnswer Gone() => Refused(ToolError.Result(ToolError.Codes.NotFound, "This app was removed."));
}
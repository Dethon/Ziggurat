using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Checks;
using McpServerApps.Egress;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Notifications;

// A page's word about its viewer's notifications, once AppPages has settled who they are and that they may
// open the app. They are the published app's: on the preview nothing is turned on or sent.
//
// A check's page (its session's own proof says so, and nothing it sends) is answered as a published one
// would be, and everything stops there: nobody's device, day or push service is looked at, and what it did
// is kept on the check's record before it is answered (CheckWrites).
public sealed class NotificationRequests(
    NotificationDevices devices, AppNotifier notifier, PublicDialler dialler, AppsSettings settings, TimeProvider clock)
{
    // One broken loop is one app session, whatever it would send.
    private readonly SessionMinutes _sent = new(clock, settings.Notifications.PerSessionPerMinute);

    private sealed record Nothing;

    private sealed record Device(string Endpoint);

    private sealed record MaybeDevice(string? Endpoint = null);

    private sealed record Subscription(string Endpoint, string P256dh, string Auth);

    private const string StatusTakes = "status takes { endpoint } or {}.";
    private const string PrepareTakes = "prepare takes {}.";
    private const string EnableTakes = "enable takes { endpoint, p256dh, auth }, as a browser's push service makes them.";
    private const string DisableTakes = "disable takes { endpoint }.";
    private const string NotifyTakes = "a notification is { title, body, path, tag }, its title required.";

    private static readonly ToolErrorResult None = ToolError.Result(ToolError.Codes.UnsupportedOperation,
        "This deployment sends no notifications.", "Show the app without them.");

    // Longer than any push service's endpoint.
    private const int MaxEndpoint = 2048;

    internal async Task<OriginAnswer> AnswerAsync(
        string operation, HttpRequest request, BuiltApp app, AppSession session, CancellationToken ct)
    {
        if (session is { Proof: ViewerProof.CheckCall, Writes: { } record })
        {
            return await MockedAsync(operation, request, record, ct);
        }

        if (session.Proof is not ViewerProof.Assertion { SessionId: var sessionId })
        {
            return Refused(ToolError.PermissionDenied(
                "Only a signed-in viewer has notifications.", "Open the published app to use them."));
        }

        if (session.Origin.Preview && operation != AppNotifications.Operations.Status)
        {
            return Refused(ToolError.Result(ToolError.Codes.UnsupportedOperation,
                "Notifications work once the app is published, not on its preview.", "Publish it, then open the published app."));
        }

        if (!settings.WebPush.IsConfigured && operation != AppNotifications.Operations.Status)
        {
            return Refused(None);
        }

        if (operation == AppNotifications.Operations.Notify && !_sent.Admitted(request.Cookies[AppSessions.CookieName] ?? ""))
        {
            return OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppNotifications.TooOften(_sent.Limit));
        }

        return operation switch
        {
            AppNotifications.Operations.Status => await ReadAsync<MaybeDevice>(request, ct) is { } asked
                ? await StatusAsync(app, session, asked.Endpoint, ct)
                : Malformed(StatusTakes),
            AppNotifications.Operations.Prepare => await ReadAsync<Nothing>(request, ct) is not null
                ? Ok(new JsonObject { ["publicKey"] = settings.WebPush.PublicKey })
                : Malformed(PrepareTakes),
            AppNotifications.Operations.Enable => await ReadAsync<Subscription>(request, ct) is { } made
                ? await EnableAsync(app, session, sessionId, made, ct)
                : Malformed(EnableTakes),
            AppNotifications.Operations.Disable => await ReadAsync<Device>(request, ct) is { } device
                ? await DisableAsync(app, session, device.Endpoint, ct)
                : Malformed(DisableTakes),
            _ => await ReadAsync<AppNotification>(request, ct) is { } notification
                ? await NotifyAsync(app, session, notification, ct)
                : Malformed(NotifyTakes)
        };
    }

    private async Task<OriginAnswer> MockedAsync(string operation, HttpRequest request, CheckWrites record, CancellationToken ct)
    {
        if (operation == AppNotifications.Operations.Status)
        {
            var available = settings.WebPush.IsConfigured;
            return await ReadAsync<MaybeDevice>(request, ct) is null
                ? Malformed(StatusTakes)
                : Ok(new JsonObject
                {
                    ["available"] = available, ["on"] = available && record.NotificationsOn, [WriteMock.MockedField] = true
                });
        }

        using var arrival = record.ArriveWrite();
        var (answer, said) = await MockAsync(operation, request, arrival, ct);
        var refused = answer.Status >= 400 ? ToolErrorResult.FromEnvelope(JsonNode.Parse(answer.Body)) : null;
        arrival.Notified(new AppNotificationEntry
        {
            // Turning them on is asked for by `prepare`, which a check's page goes no further than.
            Operation = operation == AppNotifications.Operations.Prepare ? AppNotifications.Operations.Enable : operation,
            Title = said?.Title,
            Body = said?.Body,
            Path = said?.Path,
            Tag = said?.Tag,
            Mocked = refused is null ? true : null,
            ErrorCode = refused?.ErrorCode,
            Message = refused?.Message
        });
        return answer;
    }

    private async Task<(OriginAnswer Answer, AppNotification? Said)> MockAsync(
        string operation, HttpRequest request, CheckWrites.Arrival arrival, CancellationToken ct)
    {
        if (!settings.WebPush.IsConfigured)
        {
            return (Refused(None), null);
        }

        static OriginAnswer mocked(string field, JsonNode value) => Ok(new JsonObject { [field] = value, [WriteMock.MockedField] = true });
        switch (operation)
        {
            case AppNotifications.Operations.Prepare when await ReadAsync<Nothing>(request, ct) is null:
                return (Malformed(PrepareTakes), null);
            case AppNotifications.Operations.Enable when await ReadAsync<Subscription>(request, ct) is not { } made || HostOf(made) is null:
                return (Malformed(EnableTakes), null);
            case AppNotifications.Operations.Prepare or AppNotifications.Operations.Enable:
                arrival.NotificationsOn = true;
                return (mocked("on", true), null);
            case AppNotifications.Operations.Disable when await ReadAsync<MaybeDevice>(request, ct) is null:
                return (Malformed(DisableTakes), null);
            case AppNotifications.Operations.Disable:
                arrival.NotificationsOn = false;
                return (mocked("on", false), null);
        }

        // Counted under its viewport, so a page behaves as it would at any one size.
        if (!_sent.Admitted($"{request.Cookies[AppSessions.CookieName]} viewport {arrival.Viewport}"))
        {
            return (OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppNotifications.TooOften(_sent.Limit)), null);
        }

        if (await ReadAsync<AppNotification>(request, ct) is not { } notification)
        {
            return (Malformed(NotifyTakes), null);
        }

        return notification.Problems().ToList() is { Count: > 0 } problems ? (Malformed(string.Join(" ", problems)), notification)
            : arrival.NotificationsOn ? (mocked("devices", 1), notification)
            : (Refused(AppNotifications.NoDevice), notification);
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
        if (HostOf(made) is not { } host)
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

    // Where its push service is, or null for what no browser makes.
    private static string? HostOf(Subscription made) =>
        IsPoint(made.P256dh) && Bytes(made.Auth)?.Length == 16 ? EndpointHost(made.Endpoint) : null;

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
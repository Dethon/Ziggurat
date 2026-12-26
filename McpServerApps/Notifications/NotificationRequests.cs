using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Notifications;

// A page's word about its viewer's notifications, once AppPages has settled who they are and that they may
// open the app. They are the published app's: on the preview nothing is turned on or sent.
//
// A check's page (its session's own proof says so, and nothing it sends) is answered as a published one
// would be, and everything stops there: nobody's choice, devices or day is looked at, and what it did
// is kept on the check's record before it is answered (CheckWrites).
public sealed class NotificationRequests(
    NotificationChoices choices, WebChatDevices devices, AppNotifier notifier, AppsSettings settings, TimeProvider clock)
{
    // One broken loop is one app session, whatever it would send.
    private readonly SessionMinutes _sent = new(clock, settings.Notifications.PerSessionPerMinute);

    private sealed record Nothing;

    internal async Task<OriginAnswer> AnswerAsync(
        string operation, HttpRequest request, BuiltApp app, AppSession session, CancellationToken ct)
    {
        if (session is { Proof: ViewerProof.CheckCall, Writes: { } record })
        {
            return await MockedAsync(operation, request, record, session.Refuses(AppErrors.Kinds.Notify), ct);
        }

        if (session.Proof is not ViewerProof.Assertion)
        {
            return Refused(ToolError.PermissionDenied(
                "Only a signed-in viewer has notifications.", "Open the published app to use them."));
        }

        if (session.Origin.Preview && operation != AppNotifications.Operations.Status)
        {
            return Refused(ToolError.Result(ToolError.Codes.UnsupportedOperation,
                "Notifications work once the app is published, not on its preview.", "Publish it, then open the published app."));
        }

        if (!notifier.Available && operation != AppNotifications.Operations.Status)
        {
            return Refused(AppNotifications.Unavailable);
        }

        if (operation == AppNotifications.Operations.Notify && !_sent.Admitted(request.Cookies[AppSessions.CookieName] ?? ""))
        {
            return OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppNotifications.TooOften(_sent.Limit));
        }

        if (operation == AppNotifications.Operations.Notify)
        {
            return await ReadAsync<AppNotification>(request, ct) is { } notification
                ? await NotifyAsync(app, session, notification, ct)
                : Malformed(AppNotification.Takes);
        }

        if (await ReadAsync<Nothing>(request, ct) is null)
        {
            return TakesNothing(operation);
        }

        return operation switch
        {
            AppNotifications.Operations.Status => await StatusAsync(app, session, ct),
            AppNotifications.Operations.Enable => await EnableAsync(app, session, ct),
            _ => await choices.TurnOffAsync(app, session.Person, ct) ? Stands(AppNotifications.Statuses.Off) : Gone()
        };
    }

    // refuses: the check answers each as a household that does not answer (CheckRefusals), listed as any refused one.
    private async Task<OriginAnswer> MockedAsync(
        string operation, HttpRequest request, CheckWrites record, bool refuses, CancellationToken ct)
    {
        if (refuses && operation == AppNotifications.Operations.Status)
        {
            return CheckRefusals.Answer(AppErrors.Kinds.Notify);
        }

        if (operation == AppNotifications.Operations.Status)
        {
            return await ReadAsync<Nothing>(request, ct) is null
                ? TakesNothing(operation)
                : Mocked(AppNotifications.StatusField, !notifier.Available ? AppNotifications.Statuses.Unavailable : OnOrOff(record.NotificationsOn));
        }

        // Read before anything refuses it: what is listed says what was asked, whatever answered it.
        using var arrival = record.ArriveChange();
        var said = operation == AppNotifications.Operations.Notify ? await ReadAsync<AppNotification>(request, ct) : null;
        var answer = refuses ? CheckRefusals.Answer(AppErrors.Kinds.Notify) : await MockAsync(operation, request, arrival, said, ct);
        var refused = answer.Status >= 400 ? ToolErrorResult.FromEnvelope(JsonNode.Parse(answer.Body)) : null;
        arrival.Notified(new AppNotificationEntry
        {
            Operation = operation,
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

    private async Task<OriginAnswer> MockAsync(
        string operation, HttpRequest request, CheckWrites.Arrival arrival, AppNotification? said, CancellationToken ct)
    {
        if (!notifier.Available)
        {
            return Refused(AppNotifications.Unavailable);
        }

        if (operation != AppNotifications.Operations.Notify)
        {
            if (await ReadAsync<Nothing>(request, ct) is null)
            {
                return TakesNothing(operation);
            }

            arrival.NotificationsOn = operation == AppNotifications.Operations.Enable;
            return Mocked(AppNotifications.StatusField, OnOrOff(arrival.NotificationsOn));
        }

        // Counted under its viewport, so a page behaves as it would at any one size.
        if (!_sent.Admitted($"{request.Cookies[AppSessions.CookieName]} viewport {arrival.Viewport}"))
        {
            return OriginAnswer.Envelope(StatusCodes.Status429TooManyRequests, AppNotifications.TooOften(_sent.Limit));
        }

        return said is null ? Malformed(AppNotification.Takes)
            : said.Problems().ToList() is { Count: > 0 } problems ? Malformed(string.Join(" ", problems))
            : arrival.NotificationsOn ? Mocked("devices", 1)
            : Refused(AppNotifications.Off);
    }

    // Devices that cannot be read now are not none: the choice is what is known.
    private async Task<OriginAnswer> StatusAsync(BuiltApp app, AppSession session, CancellationToken ct) =>
        Stands(!notifier.Available || session.Origin.Preview ? AppNotifications.Statuses.Unavailable
            : !await choices.IsOnAsync(app, session.Person, ct) ? AppNotifications.Statuses.Off
            : await devices.OfAsync(session.Person, ct) is { Count: 0 } ? AppNotifications.Statuses.WebChat
            : AppNotifications.Statuses.On);

    // With nowhere to tell them it keeps nothing, so a page that says it is on is never wrong about that.
    private async Task<OriginAnswer> EnableAsync(BuiltApp app, AppSession session, CancellationToken ct) =>
        await devices.OfAsync(session.Person, ct) switch
        {
            null => OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, ToolError.TransientDependency(
                "Where this person has WebChat's notifications could not be read just now, so this app's were not turned on.",
                "Turn them on again in a moment.")),
            { Count: 0 } => Stands(AppNotifications.Statuses.WebChat),
            _ => await choices.TurnOnAsync(app, session.Person, ct) ? Stands(AppNotifications.Statuses.On) : Gone()
        };

    private async Task<OriginAnswer> NotifyAsync(
        BuiltApp app, AppSession session, AppNotification notification, CancellationToken ct)
    {
        if (notification.Problems().ToList() is { Count: > 0 } problems)
        {
            return Malformed(string.Join(" ", problems));
        }

        return await notifier.SendAsync(app, session.Person, notification, settings.Notifications.PushTimeout, ct) switch
        {
            NotificationOutcome.Told { Devices: var told } => Ok(new JsonObject { ["devices"] = told }),
            NotificationOutcome.Capped { Limit: var limit, FreesAt: var freesAt } =>
                OriginAnswer.Json(StatusCodes.Status429TooManyRequests, AppNotifications.Capped(limit, freesAt)),
            NotificationOutcome.Off => Refused(AppNotifications.Off),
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

    private static string OnOrOff(bool on) => on ? AppNotifications.Statuses.On : AppNotifications.Statuses.Off;

    private static OriginAnswer Stands(string status) => Ok(new JsonObject { [AppNotifications.StatusField] = status });

    private static OriginAnswer Mocked(string field, JsonNode value) =>
        Ok(new JsonObject { [field] = value, [WriteMock.MockedField] = true });

    private static OriginAnswer TakesNothing(string operation) => Malformed($"{operation} takes {{}}: no device, address or person.");

    private static OriginAnswer Ok(JsonObject answer) => OriginAnswer.Json(StatusCodes.Status200OK, answer);

    private static OriginAnswer Refused(ToolErrorResult error) =>
        OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity, error);

    private static OriginAnswer Malformed(string why) =>
        OriginAnswer.Envelope(StatusCodes.Status400BadRequest, ToolError.Result(ToolError.Codes.InvalidArgument, why));

    private static OriginAnswer Gone() => Refused(ToolError.Result(ToolError.Codes.NotFound, "This app was removed."));
}
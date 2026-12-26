using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;
using McpServerApps.Calls;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using Microsoft.AspNetCore.Http;

namespace McpServerApps.Notifications;

// A page's word about its viewer's notifications (POST /_notifications/<operation>). They are the published app's: on the
// preview nothing is turned on or sent.
//
// A check's page is answered as a published one would be, and everything stops there: nobody's choice, devices or day
// is looked at, and what it did is on the check's record (CheckRecord).
public sealed class NotificationRequests(
    NotificationChoices choices, WebChatDevices devices, AppNotifier notifier, AppsSettings settings, TimeProvider clock) : IPageCallKind
{
    // One broken loop is one app session, whatever it would send.
    private readonly SessionMinutes _sent = new(clock, settings.Notifications.PerSessionPerMinute, OriginAnswer.Envelope(
        StatusCodes.Status429TooManyRequests, AppNotifications.TooOften(settings.Notifications.PerSessionPerMinute)));

    private sealed record Nothing;

    IReadOnlyList<PageCall> IPageCallKind.Calls =>
    [
        // How things stand, which a page asks before anything is on: withheld nowhere, and no change for a check to list.
        Stand(AppNotifications.Operations.Status, StatusAsync,
            viewport => !notifier.Available ? AppNotifications.Statuses.Unavailable : OnOrOff(viewport.NotificationsOn)) with
        {
            Withheld = null, Listed = (_, _) => [], Awaited = false
        },
        Stand(AppNotifications.Operations.Enable, EnableAsync, viewport => OnOrOff(viewport.NotificationsOn = true)),
        Stand(AppNotifications.Operations.Disable, DisableAsync, viewport => OnOrOff(viewport.NotificationsOn = false)),
        Call(AppNotifications.Operations.Notify, Read<AppNotification>, AppNotification.Takes, NotifyAsync, MockedNotify) with { Rate = _sent }
    ];

    // One that takes nothing, and answers how things stand.
    private PageCall Stand(
        string operation, Func<PageRequest, CancellationToken, Task<OriginAnswer>> answer, Func<CheckRecord.Viewport, string> mocked) =>
        Call(operation, Read<Nothing>, $"{operation} takes {{}}: no device, address or person.", answer,
            (_, viewport) => Mocked(AppNotifications.StatusField, mocked(viewport)));

    private PageCall Call(
        string operation, Func<byte[], object?> shape, string takes, Func<PageRequest, CancellationToken, Task<OriginAnswer>> answer,
        Func<PageRequest, CheckRecord.Viewport, OriginAnswer> mocked) => new()
        {
            Path = $"{AppNotifications.OriginPath}/{operation}",
            Kind = AppErrors.Kinds.Notify,
            MaxBytes = AppNotifications.MaxBodyBytes,
            Shape = shape,
            Malformed = Malformed(takes),
            Unchecked = PageCall.Alike("nothing was done", "Try again in a moment."),
            Withheld = Withheld,
            Answer = answer,
            Mocked = mocked,
            Listed = (asked, answered) => [Entry(operation, asked.Said as AppNotification, answered.Refusal)],
            Awaited = true
        };

    private OriginAnswer? Withheld(Admission.Open open) =>
        open.Session is { Check: null, Origin.Preview: true }
            ? Refused(ToolError.Result(ToolError.Codes.UnsupportedOperation,
                "Notifications work once the app is published, not on its preview.", "Publish it, then open the published app."))
            : notifier.Available ? null : Refused(AppNotifications.Unavailable);

    private static AppNotificationEntry Entry(string operation, AppNotification? said, ToolErrorResult? refused) => new()
    {
        Operation = operation,
        Title = said?.Title,
        Body = said?.Body,
        Path = said?.Path,
        Tag = said?.Tag,
        Mocked = refused is null ? true : null,
        ErrorCode = refused?.ErrorCode,
        Message = refused?.Message
    };

    // Devices that cannot be read now are not none: the choice is what is known.
    private async Task<OriginAnswer> StatusAsync(PageRequest asked, CancellationToken ct) =>
        Stands(!notifier.Available || asked.Session.Origin.Preview ? AppNotifications.Statuses.Unavailable
            : !await choices.IsOnAsync(asked.App, asked.Session.Person, ct) ? AppNotifications.Statuses.Off
            : await devices.OfAsync(asked.Session.Person, ct) is { Count: 0 } ? AppNotifications.Statuses.WebChat
            : AppNotifications.Statuses.On);

    // With nowhere to tell them it keeps nothing, so a page that says it is on is never wrong about that.
    private async Task<OriginAnswer> EnableAsync(PageRequest asked, CancellationToken ct) =>
        await devices.OfAsync(asked.Session.Person, ct) switch
        {
            null => OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, ToolError.TransientDependency(
                "Where this person has WebChat's notifications could not be read just now, so this app's were not turned on.",
                "Turn them on again in a moment.")),
            { Count: 0 } => Stands(AppNotifications.Statuses.WebChat),
            _ => await choices.TurnOnAsync(asked.App, asked.Session.Person, ct) ? Stands(AppNotifications.Statuses.On) : Gone()
        };

    private async Task<OriginAnswer> DisableAsync(PageRequest asked, CancellationToken ct) =>
        await choices.TurnOffAsync(asked.App, asked.Session.Person, ct) ? Stands(AppNotifications.Statuses.Off) : Gone();

    private async Task<OriginAnswer> NotifyAsync(PageRequest asked, CancellationToken ct)
    {
        var said = (AppNotification)asked.Said!;
        if (Unsayable(said) is { } unsayable)
        {
            return unsayable;
        }

        return await notifier.SendAsync(asked.App, asked.Session.Person, said, settings.Notifications.PushTimeout, ct) switch
        {
            NotificationOutcome.Told { Devices: var told } => Ok(new JsonObject { ["devices"] = told }),
            NotificationOutcome.Capped { Limit: var limit, FreesAt: var freesAt } =>
                OriginAnswer.Json(StatusCodes.Status429TooManyRequests, AppNotifications.Capped(limit, freesAt)),
            NotificationOutcome.Off => Refused(AppNotifications.Off),
            NotificationOutcome.NoDevice => Refused(AppNotifications.NoDevice),
            _ => OriginAnswer.Envelope(StatusCodes.Status503ServiceUnavailable, AppNotifications.NotNow)
        };
    }

    private static OriginAnswer MockedNotify(PageRequest asked, CheckRecord.Viewport viewport) =>
        Unsayable((AppNotification)asked.Said!)
        ?? (viewport.NotificationsOn ? Mocked("devices", 1) : Refused(AppNotifications.Off));

    private static OriginAnswer? Unsayable(AppNotification said) =>
        said.Problems().ToList() is { Count: > 0 } problems ? Malformed(string.Join(" ", problems)) : null;

    private static T? Read<T>(byte[] body) where T : class
    {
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

    private static OriginAnswer Ok(JsonObject answer) => OriginAnswer.Json(StatusCodes.Status200OK, answer);

    private static OriginAnswer Refused(ToolErrorResult error) =>
        OriginAnswer.Envelope(StatusCodes.Status422UnprocessableEntity, error);

    private static OriginAnswer Malformed(string why) =>
        OriginAnswer.Envelope(StatusCodes.Status400BadRequest, ToolError.Result(ToolError.Codes.InvalidArgument, why));

    private static OriginAnswer Gone() => Refused(ToolError.Result(ToolError.Codes.NotFound, "This app was removed."));
}
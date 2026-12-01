using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Domain.Tools;

namespace Domain.Apps;

// A built app's notifications, spelled once for the client library that asks and the apps server that
// answers: each operation a POST to OriginPath/<operation> on the app's own origin. They are always the
// viewer's own: no operation names who is told, and none lists whose devices there are.
public static class AppNotifications
{
    public const string OriginPath = "/_notifications";

    public static class Operations
    {
        // How things stand for this viewer, as one of Statuses.
        public const string Status = "status";

        // Turned on for this viewer, wherever they have WebChat's notifications: it names no device, so no
        // app can say where they are told. Answered as status is, `webchat` when it turned nothing on.
        public const string Enable = "enable";

        public const string Disable = "disable";

        // One notification, to every device this viewer has WebChat's notifications on.
        public const string Notify = "notify";

        public static readonly IReadOnlyList<string> All = [Status, Enable, Disable, Notify];
    }

    // What status, enable and disable answer, under StatusField.
    public static class Statuses
    {
        public const string On = "on";
        public const string Off = "off";

        // WebChat's notifications are on on none of their devices, so there is nowhere to tell them.
        public const string WebChat = "webchat";

        // There are none here: on the preview, or in a deployment that sends none.
        public const string Unavailable = "unavailable";

        public static readonly IReadOnlyList<string> All = [On, Off, WebChat, Unavailable];
    }

    public const string StatusField = "status";

    // Where a page links to have WebChat's notifications turned on: on its own origin, and sent on to WebChat,
    // which asks its browser as it opens.
    public const string WebChatPath = "/_app/webchat";

    // When a notification may be sent again, beside an envelope whose day is spent.
    public const string FreesAtField = "freesAt";

    public static ToolErrorResult TooOften(int limit) => ToolError.RateLimited(
        $"This page has reached its limit of {limit} notifications a minute, so nothing was sent.",
        "Show that the app is notifying too often; it may again within the minute.");

    public static readonly ToolErrorResult Off = ToolError.Result(ToolError.Codes.NotFound,
        "This person has not turned this app's notifications on.",
        "Offer a button that turns them on (apps.notifications.enable).");

    public static readonly ToolErrorResult NoDevice = ToolError.Result(ToolError.Codes.NotFound,
        "This person has WebChat's notifications on on none of their devices.",
        "Offer a link that opens WebChat, which turns them on (apps.notifications.webChat).");

    public static readonly ToolErrorResult NotNow = ToolError.TransientDependency(
        "None of this person's devices could be told just now.", "Try again in a moment.");

    public static JsonObject Capped(int limit, DateTimeOffset? freesAt)
    {
        var envelope = ToolError.Result(ToolError.Codes.QuotaExceeded,
            $"This app has reached its limit of {limit} notifications to this person over the last 24 hours, so nothing was sent.",
            freesAt is { } at
                ? $"Show that it has reached its limit; it may notify them again from {at:yyyy-MM-dd HH:mm} UTC."
                : "Show that this app may not notify anyone.").ToNode();
        if (freesAt is { } next)
        {
            envelope[FreesAtField] = next.ToString("O");
        }

        return envelope;
    }

    // A whole body's bound: the largest, a notification's, is some three thousand bytes.
    public const int MaxBodyBytes = 8 * 1024;

    // The deployment has no keys to notify with, or nowhere WebChat keeps its devices.
    public static readonly ToolErrorResult Unavailable = ToolError.Result(ToolError.Codes.UnsupportedOperation,
        "This deployment sends no notifications.", "Show the app without them.");

    // Strict: a field the shape does not name, or one given twice, refuses the whole body.
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };
}

// What an app says to its viewer. Path is where a tap opens it, on the app's own origin; Tag names its
// subject, a later one of the same replacing it.
public sealed record AppNotification(string Title, string? Body = null, string? Path = null, string? Tag = null)
{
    public const string Takes = "a notification is { title, body, path, tag }, its title required.";

    public const int MaxTitle = 80;
    public const int MaxBody = 240;
    public const int MaxPath = 300;
    public const int MaxTag = 60;

    // What an app said, in bytes. A push is one record of 4,096 with its encryption in it; this leaves room
    // for what the server adds (Pushed), whatever script the words are in.
    public const int MaxBytes = 3000;

    // Words go as themselves: escaped, each letter outside ASCII would be six bytes.
    private static readonly JsonSerializerOptions _payload = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // What an app's notification starts with. Its name is its author's word, and could be a title of WebChat's
    // own ("Approval needed"): this is what nothing an author writes can take away or stand in for.
    public const string Label = "App";

    // What WebChat's worker is sent (push-handler.js), with what is the server's to say. The label and then
    // the app's name come first, so they are there however much is cut short; names may be shared, so one
    // does not prove which app it is, only that it is one. Where it leads is the app's own address; its tag
    // is the app's own, so it replaces nothing else's. `app` is how the worker knows it is an app's, and one
    // from before shows the title and body all the same.
    public string Pushed(string appId, string appName, string appLink) => JsonSerializer.Serialize(new
    {
        app = appId,
        title = Visible(appName) is { Length: > 0 } name ? $"{Label} · {name}: {Title}" : $"{Label}: {Title}",
        body = Body ?? "",
        url = appLink.TrimEnd('/') + (OwnPath(Path ?? "/") ?? "/"),
        tag = Tag is null ? null : $"app:{appId}:{Tag}"
    }, _payload);

    // Without what is not seen or turns the text about it round: controls, zero-width and direction marks.
    private static string Visible(string name) => string.Concat(name.EnumerateRunes()
        .Where(rune => Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))).Trim();

    public IEnumerable<string> Problems()
    {
        if (string.IsNullOrWhiteSpace(Title) || Title.Length > MaxTitle || Title.Any(char.IsControl))
        {
            yield return $"title is 1 to {MaxTitle} characters on one line.";
        }

        if (Body?.Length > MaxBody)
        {
            yield return $"body is at most {MaxBody} characters.";
        }

        if (Path is not null && OwnPath(Path) is null)
        {
            yield return $"path is a path of this app, at most {MaxPath} characters, such as /today: never another address.";
        }

        if (Tag is not null && (Tag.Length is 0 or > MaxTag || Tag.Any(char.IsControl)))
        {
            yield return $"tag is 1 to {MaxTag} characters on one line.";
        }

        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(this, _payload)) > MaxBytes)
        {
            yield return $"the whole notification is at most {MaxBytes} bytes.";
        }
    }

    // A path of the app's own from its root, or null for anything else. One written as a page writes a link
    // (`./`, `today`) is from the root too: what notifies may be a script, which is nowhere. **It is rooted
    // before it is judged**, and what is sent is what was judged, since it goes straight after the app's host.
    // A browser reads `//host` and `/\host` as another origin, and drops tabs and line breaks before it does.
    private static string? OwnPath(string path)
    {
        var rooted = path.StartsWith('/') ? path : $"/{(path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path)}";
        var isAnAddress = path.IndexOfAny([':', '/', '?', '#']) is var first and >= 0 && path[first] == ':';
        return !isAnAddress && rooted.Length <= MaxPath && !rooted.StartsWith("//", StringComparison.Ordinal)
               && !rooted.Contains('\\') && !rooted.Any(char.IsControl)
            ? rooted
            : null;
    }
}
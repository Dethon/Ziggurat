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
        // Whether notifications can be had here, and whether this viewer has them on the device named.
        public const string Status = "status";

        // The key a browser subscribes with. Asked before anything of the browser's is, so what the
        // server refuses never prompts anybody.
        public const string Prepare = "prepare";

        // What the browser's push service made, kept as this viewer's device.
        public const string Enable = "enable";

        public const string Disable = "disable";

        // One notification, to every device this viewer turned this app's notifications on for.
        public const string Notify = "notify";

        public static readonly IReadOnlyList<string> All = [Status, Prepare, Enable, Disable, Notify];
    }

    // When a notification may be sent again, beside an envelope whose day is spent.
    public const string FreesAtField = "freesAt";

    public static ToolErrorResult TooOften(int limit) => ToolError.RateLimited(
        $"This page has reached its limit of {limit} notifications a minute, so nothing was sent.",
        "Show that the app is notifying too often; it may again within the minute.");

    public static readonly ToolErrorResult NoDevice = ToolError.Result(ToolError.Codes.NotFound,
        "Notifications are on for none of this person's devices.",
        "Offer a button that turns them on (apps.notifications.enable).");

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

    // A whole body's bound: the largest, a subscription's, is a few hundred bytes.
    public const int MaxBodyBytes = 8 * 1024;

    // Strict: a field the shape does not name, or one given twice, refuses the whole body.
    // The deployment has no keys to notify with.
    public static readonly ToolErrorResult Unavailable = ToolError.Result(ToolError.Codes.UnsupportedOperation,
        "This deployment sends no notifications.", "Show the app without them.");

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

    // What the worker is sent, in bytes. A push is one record of 4,096 with its encryption in it; this
    // leaves room, whatever script the words are in.
    public const int MaxPayloadBytes = 3000;

    // Words go as themselves: escaped, each letter outside ASCII would be six bytes.
    private static readonly JsonSerializerOptions _payload = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Payload() => JsonSerializer.Serialize(this, _payload);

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

        if (Path is not null && !IsOwnPath(Path))
        {
            yield return $"path is a path of this app, '/' and at most {MaxPath} characters, such as /today: never another address.";
        }

        if (Tag is not null && (Tag.Length is 0 or > MaxTag || Tag.Any(char.IsControl)))
        {
            yield return $"tag is 1 to {MaxTag} characters on one line.";
        }

        if (System.Text.Encoding.UTF8.GetByteCount(Payload()) > MaxPayloadBytes)
        {
            yield return $"the whole notification is at most {MaxPayloadBytes} bytes.";
        }
    }

    // A browser reads `//host` and `/\host` as another origin, and drops tabs and line breaks before it does.
    public static bool IsOwnPath(string path) =>
        path.Length <= MaxPath && path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal)
        && !path.Contains('\\') && !path.Any(char.IsControl);
}
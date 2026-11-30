using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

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

    // A whole body's bound: the largest, a subscription's, is a few hundred bytes.
    public const int MaxBodyBytes = 8 * 1024;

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
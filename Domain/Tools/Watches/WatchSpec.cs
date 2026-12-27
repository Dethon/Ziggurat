using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Alerts;
using Domain.Json;

namespace Domain.Tools.Watches;

// A watch.json that is none. It names the field it refused, because the agent fixes the file from the
// message in the same turn.
public sealed class WatchSpecException(string message) : Exception(message);

// What the agent writes to `/watchers/<id>/watch.json`, whoever keeps the watch: a human name, when it
// fires, what it then does in order, and who for. The triggers, the conditions and the effects are the
// keeper's own to know; the rest of the file is one shape.
public abstract record WatchSpec
{
    private static readonly string[] _fields =
        ["name", "triggers", "conditions", "effects", "once", "enabled", "deliverTo", "userId"];

    private static readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    public required string Name { get; init; }
    public bool Once { get; init; }
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string>? DeliverTo { get; init; }
    public string? UserId { get; init; }

    // What the watch asks its agent when it fires, in the order the effects are written.
    public abstract IReadOnlyList<string> Prompts { get; }

    // The keeper's three lists as the file writes them: what the `lists` of Read reads back.
    protected abstract (JsonArray Triggers, JsonArray Conditions, JsonArray Effects) Lists();

    // The file as the agent reads it back: every field it may write, in the order the guide lists
    // them, with the optional ones present as null so an edit can find them.
    public string ToJson()
    {
        var (triggers, conditions, effects) = Lists();
        return new JsonObject
        {
            ["name"] = Name,
            ["triggers"] = triggers,
            ["conditions"] = conditions,
            ["effects"] = effects,
            ["once"] = Once,
            ["enabled"] = Enabled,
            ["deliverTo"] = DeliverTo is null ? null : new JsonArray([.. DeliverTo.Select(d => (JsonNode)d)]),
            ["userId"] = UserId
        }.ToJsonString(_json);
    }

    // An effect holds its kind and `fields`, and nothing else: a misspelt one would be dropped without a word.
    public static void OnlyFields(JsonObject effect, string where, params IEnumerable<string> fields)
    {
        if (effect.Select(field => field.Key).FirstOrDefault(key => key != "kind" && !fields.Contains(key, StringComparer.Ordinal)) is { } unknown)
        {
            throw new WatchSpecException(
                $"{where}.{unknown} is not a field of a {effect["kind"]} effect; its fields are kind, {string.Join(", ", fields)}");
        }
    }

    // Each effect's `insistent`, null where it has none, as a file is written. A keeper reads its kept watches without
    // this: one written before still warns.
    public static void CheckInsistent(IEnumerable<JsonObject?> ofEffects)
    {
        var refused = ofEffects
            .Select((insistent, index) => insistent is null || WrittenInsistent.Refusal(insistent) is not { } refusal
                ? null
                : $"effects[{index}].{refusal}")
            .FirstOrDefault(refusal => refusal is not null);
        if (refused is not null)
        {
            throw new WatchSpecException(refused);
        }
    }

    // The text as `parse` reads it, or null where it is no watch.
    public static TSpec? OrNone<TSpec>(Func<string, TSpec> parse, string text) where TSpec : WatchSpec
    {
        try
        {
            return parse(text);
        }
        catch (WatchSpecException)
        {
            return null;
        }
    }

    // The text as a file of the keeper's: `lists` reads the three lists off it, given its name.
    protected static TSpec Read<TSpec>(string content, Func<string, JsonObject, TSpec> lists) where TSpec : WatchSpec
    {
        JsonNode? root;
        try
        {
            root = WrittenJson.Node(content, WrittenJson.EachFieldOnce);
        }
        catch (JsonException ex)
        {
            throw new WatchSpecException($"watch.json is not valid JSON: {ex.Message}");
        }

        if (root is not JsonObject watch)
        {
            throw new WatchSpecException("watch.json must be a JSON object");
        }

        if (watch.Select(field => field.Key).FirstOrDefault(key => !_fields.Contains(key, StringComparer.Ordinal)) is { } unknown)
        {
            throw new WatchSpecException($"unknown field '{unknown}'; the fields are {string.Join(", ", _fields)}");
        }

        var name = watch["name"] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw new WatchSpecException("name is required");

        return lists(name, watch) with
        {
            Once = Flag(watch, "once", false),
            Enabled = Flag(watch, "enabled", true),
            DeliverTo = watch["deliverTo"] switch
            {
                null or JsonArray { Count: 0 } => null,
                JsonArray targets when targets.All(t => t is JsonValue v && v.TryGetValue<string>(out _)) =>
                    [.. targets.Select(t => t!.GetValue<string>())],
                _ => throw new WatchSpecException("deliverTo must be a list of channel ids, e.g. [\"telegram\"] or [\"voice:office-01\"]")
            },
            UserId = watch["userId"] switch
            {
                null => null,
                JsonValue user when user.TryGetValue<string>(out var id) => id,
                _ => throw new WatchSpecException("userId must be a string")
            }
        };
    }

    // A list the file cannot do without; `of` says what it holds to a file that gives none.
    protected static JsonArray ListOf(JsonObject watch, string field, string of) =>
        watch[field] is JsonArray { Count: > 0 } list
            ? list
            : throw new WatchSpecException($"{field} must be a non-empty list{of}");

    protected static JsonArray? OptionalListOf(JsonObject watch, string field, string what) =>
        watch[field] switch
        {
            null or JsonArray { Count: 0 } => null,
            JsonArray list => list,
            _ => throw new WatchSpecException($"{field} must be {what}")
        };

    private static bool Flag(JsonObject watch, string field, bool fallback) =>
        watch[field] switch
        {
            null => fallback,
            JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
            _ => throw new WatchSpecException($"{field} must be true or false")
        };
}
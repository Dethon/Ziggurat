using System.Text.Json.Nodes;
using Domain.Tools.Watches;

namespace Domain.Tools.HomeAssistant.Vfs;

public abstract record HaWatchEffect
{
    public const string PromptKind = "prompt";
    public const string AnnounceKind = "announce";
    public const string ActionsKind = "actions";

    public abstract string Kind { get; }

    // What an effect of its kind may hold beside it.
    public abstract IReadOnlyList<string> Fields { get; }

    // The effect exactly as it was authored: what the automation's description keeps and what
    // watch.json reads back.
    public abstract JsonObject ToJson();

    public static HaWatchEffect Parse(JsonNode? node, string where)
    {
        if (node is not JsonObject effect)
        {
            throw new WatchSpecException($"{where} must be an object with a kind");
        }

        var kind = StringOf(effect, "kind", where);
        return kind switch
        {
            PromptKind => new HaPromptEffect(RequiredText(effect, "prompt", where)),
            AnnounceKind => new HaAnnounceEffect(
                RequiredText(effect, "text", where),
                effect["target"] as JsonObject ?? throw new WatchSpecException(
                    $"{where}.target is required: an object with satelliteId, satelliteIds, room or all"),
                effect["insistent"] switch
                {
                    null => null,
                    JsonObject insistent => insistent.DeepClone().AsObject(),
                    _ => throw new WatchSpecException($"{where}.insistent must be an object (use {{}} for the defaults)")
                }),
            ActionsKind => new HaActionsEffect(
                effect["actions"] is JsonArray { Count: > 0 } actions
                    ? [.. actions.Select((action, index) => ActionOf(action, $"{where}.actions[{index}]"))]
                    : throw new WatchSpecException($"{where}.actions must be a non-empty list of Home Assistant actions")),
            _ => throw new WatchSpecException(
                $"{where}.kind '{kind}' is not one of {PromptKind}, {AnnounceKind}, {ActionsKind}")
        };
    }

    // A service named bare is a word, not an action, and the home would refuse the whole automation for it.
    private static JsonObject ActionOf(JsonNode? action, string where) =>
        action is JsonObject given
            ? given.DeepClone().AsObject()
            : throw new WatchSpecException(
                $"{where} must be an object: a Home Assistant action such as "
                + """{"action": "light.turn_on", "target": {"entity_id": "light.kitchen"}}""");

    private static string StringOf(JsonObject effect, string field, string where) =>
        effect[field] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : throw new WatchSpecException($"{where}.{field} is required");

    private static string RequiredText(JsonObject effect, string field, string where)
    {
        var text = StringOf(effect, field, where);
        return string.IsNullOrWhiteSpace(text)
            ? throw new WatchSpecException($"{where}.{field} must not be empty")
            : text;
    }
}

public sealed record HaPromptEffect(string Prompt) : HaWatchEffect
{
    public override string Kind => PromptKind;

    public override IReadOnlyList<string> Fields => ["prompt"];

    public override JsonObject ToJson() => new() { ["kind"] = Kind, ["prompt"] = Prompt };
}

public sealed record HaAnnounceEffect(string Text, JsonObject Target, JsonObject? Insistent) : HaWatchEffect
{
    public override string Kind => AnnounceKind;

    public override IReadOnlyList<string> Fields => ["text", "target", "insistent"];

    public override JsonObject ToJson()
    {
        var json = new JsonObject { ["kind"] = Kind, ["text"] = Text, ["target"] = Target.DeepClone() };
        if (Insistent is not null)
        {
            json["insistent"] = Insistent.DeepClone();
        }
        return json;
    }
}

public sealed record HaActionsEffect(IReadOnlyList<JsonObject> Actions) : HaWatchEffect
{
    public override string Kind => ActionsKind;

    public override IReadOnlyList<string> Fields => ["actions"];

    public override JsonObject ToJson() => new() { ["kind"] = Kind, ["actions"] = new JsonArray([.. Actions.Select(a => a.DeepClone())]) };
}

// A home watch's file: Home Assistant's own triggers and conditions passed through as written, and the
// ordered effects.
public sealed record HaWatchSpec : WatchSpec
{
    public required JsonArray Triggers { get; init; }
    public JsonArray? Conditions { get; init; }
    public required IReadOnlyList<HaWatchEffect> Effects { get; init; }

    public override IReadOnlyList<string> Prompts => [.. Effects.OfType<HaPromptEffect>().Select(p => p.Prompt)];

    public static HaWatchSpec Parse(string content) => Read(content, (name, watch) => new HaWatchSpec
    {
        Name = name,
        Triggers = ListOf(watch, "triggers", " of Home Assistant triggers").DeepClone().AsArray(),
        Conditions = OptionalListOf(watch, "conditions", "a list of Home Assistant conditions")?.DeepClone().AsArray(),
        Effects = [.. ListOf(watch, "effects", ", each {kind: prompt|announce|actions, ...}")
            .Select((effect, index) => Written(effect, $"effects[{index}]"))]
    });

    // Asked of the file somebody writes alone: a watch the home keeps with a field nobody reads is one all the same.
    private static HaWatchEffect Written(JsonNode? effect, string where)
    {
        var read = HaWatchEffect.Parse(effect, where);
        OnlyFields(effect!.AsObject(), where, read.Fields);
        return read;
    }

    protected override (JsonArray Triggers, JsonArray Conditions, JsonArray Effects) Lists() =>
        (Triggers.DeepClone().AsArray(), Conditions?.DeepClone().AsArray() ?? [], [.. Effects.Select(e => (JsonNode)e.ToJson())]);
}
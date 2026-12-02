using System.Text.Json.Nodes;
using Domain.Contracts;

namespace Domain.Tools.HomeAssistant.Vfs;

// The values a `state` selector takes for one entity, read from the list its state carries. Home
// Assistant's own UI resolves the selector the same way: with no attribute it is the entity's
// possible states (a climate's `hvac_modes`, a select's `options`), with one it is that attribute's
// list, whose name is HA's per attribute (`source` → `source_list`, `preset_mode` → `preset_modes`).
public static class HaStateChoices
{
    private static readonly Dictionary<string, string> _stateLists = new(StringComparer.Ordinal)
    {
        ["climate"] = "hvac_modes",
        ["select"] = "options",
        ["input_select"] = "options",
        ["water_heater"] = "operation_list"
    };

    private static readonly Dictionary<string, string> _attributeLists = new(StringComparer.Ordinal)
    {
        ["mode"] = "available_modes"
    };

    public static IReadOnlyList<string> For(HaEntityState entity, string? attribute)
    {
        var candidates = attribute is null
            ? _stateLists.TryGetValue(HaCatalog.ClassOf(entity.EntityId), out var stateList) ? [stateList] : []
            : _attributeLists.TryGetValue(attribute, out var named)
                ? [named]
                : new[] { $"{attribute}s", $"{attribute}_list" };
        return candidates
            .Select(name => entity.Attributes.GetValueOrDefault(name))
            .OfType<JsonArray>()
            .Select(list => list.OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var text) ? text : null)
                .OfType<string>()
                .ToList())
            .FirstOrDefault(list => list.Count > 0) ?? [];
    }
}
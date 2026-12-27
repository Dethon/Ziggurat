using System.Text;
using System.Text.Json.Nodes;
using Domain.Contracts;

namespace Domain.Tools.HomeAssistant.Vfs;

public static class HaServiceHelpRenderer
{
    // Rendered for one entity, not for the service alone: a field that takes one of the entity's own
    // states or attribute values (`--hvac_mode`, `--preset_mode`, `--source`) lists that entity's.
    public static string Render(HaEntityState entity, HaServiceDefinition svc)
    {
        var sb = new StringBuilder();
        sb.Append(svc.Service).Append(" — call ")
          .Append(svc.Domain).Append('.').Append(svc.Service)
          .Append(" on ").Append(entity.EntityId).Append('\n');

        if (!string.IsNullOrWhiteSpace(svc.Description))
        {
            sb.Append(svc.Description!.Trim()).Append('\n');
        }

        if (svc.Fields.Count == 0)
        {
            return sb.Append("  (no arguments)\n").ToString();
        }

        foreach (var (name, field) in svc.Fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var type = TypeOf(field.Selector, entity);
            sb.Append("  --").Append(name).Append("  ").Append(type);
            if (field.Required)
            {
                sb.Append("  (required)");
            }
            if (!string.IsNullOrWhiteSpace(field.Description))
            {
                sb.Append("  ").Append(field.Description!.Trim());
            }
            // A list of choices already says what a value looks like; anything else is shown one.
            if (!type.StartsWith("ONE OF", StringComparison.Ordinal) && Example(field.Example) is { } example)
            {
                sb.Append("  e.g. ").Append(example);
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public static string TypeOf(JsonNode? selector, HaEntityState? entity = null)
    {
        if (selector is null)
        {
            return "TEXT";
        }
        if (selector["number"] is JsonNode number)
        {
            // Home Assistant's step is a number, or the word `any` for one that need not be whole.
            var whole = number["step"] is not JsonValue step || (step.TryGetValue<double>(out var size) && size % 1 == 0);
            var kind = whole ? "INT" : "FLOAT";
            var min = number["min"];
            var max = number["max"];
            return min is not null && max is not null ? $"{kind} {min}-{max}" : kind;
        }
        if (selector["boolean"] is not null)
        {
            return "BOOL";
        }
        if (selector["select"]?["options"] is JsonArray options)
        {
            var opts = options.Select(o => o is JsonObject obj ? obj["value"]?.ToString() : o?.ToString());
            return $"ONE OF [{string.Join(",", opts)}]";
        }
        if (selector["state"] is JsonNode state && entity is not null
            && HaStateChoices.For(entity, state["attribute"]?.GetValue<string>()) is { Count: > 0 } choices)
        {
            return $"ONE OF [{string.Join(",", choices)}]";
        }
        if (selector["duration"] is JsonNode duration)
        {
            return duration["enable_second"]?.GetValue<bool>() == true ? "DURATION HH:MM:SS" : "DURATION HH:MM";
        }
        if (selector["object"] is not null)
        {
            return "TEXT or JSON";
        }
        // HA's `area` selector means the field wants an area_id — the lowercase registry slug
        // (e.g. `salon`), shown in the setup-index parens and as the /ha/areas/<room> segment,
        // NOT the display name. The help line spells out where to read it because this is the
        // one place the model reliably looks: the prompt's own version of the rule was skipped
        // one armed run in three, a slugified synonym of the user's words passed instead.
        if (selector["area"] is not null)
        {
            return "AREA_ID (slug: read it verbatim from the setup index heading, never derived from the room's name)";
        }
        return "TEXT";
    }

    private static string? Example(JsonNode? example) => example switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => string.IsNullOrWhiteSpace(text) ? null : text,
        _ => example.ToJsonString()
    };
}
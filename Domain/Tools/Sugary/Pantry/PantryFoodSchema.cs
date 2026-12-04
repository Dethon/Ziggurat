using System.Text.Json;
using Domain.DTOs.Channel;

namespace Domain.Tools.Sugary.Pantry;

// The shape a pantry food's turn asks the answer in. It goes out on the channel message exactly as
// written, so it already satisfies strict mode: every property required, nothing else allowed.
public static class PantryFoodSchema
{
    public const string Name = "pantry_food";

    private const string Json =
        """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["understood", "name", "unit", "carbsPer100g", "portionGrams", "portionCarbs", "note"],
          "properties": {
            "understood": { "type": "boolean" },
            "name": { "anyOf": [{ "type": "string" }, { "type": "null" }] },
            "unit": { "type": "string", "enum": ["g", "ml"] },
            "carbsPer100g": { "anyOf": [{ "type": "number" }, { "type": "null" }] },
            "portionGrams": { "anyOf": [{ "type": "number" }, { "type": "null" }] },
            "portionCarbs": { "anyOf": [{ "type": "number" }, { "type": "null" }] },
            "note": { "anyOf": [{ "type": "string" }, { "type": "null" }] }
          }
        }
        """;

    public static ResponseFormat Format { get; } = new()
    {
        Name = Name,
        Schema = JsonSerializer.Deserialize<JsonElement>(Json)
    };
}
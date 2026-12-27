using System.Text.Json.Nodes;
using Domain.DTOs.Voice;

namespace Domain.Alerts;

// How an alarm is to ring as somebody writes it, into a watch or an event on the alarms calendar. What cannot be
// rung by is refused there, naming the field, while its writer is there to put it right; one kept already is never
// refused, and rings by the default (RingPlan).
public static class WrittenInsistent
{
    private static readonly IReadOnlySet<string> _numbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        nameof(InsistentOptions.GapSeconds),
        nameof(InsistentOptions.MaxRepeats),
        nameof(InsistentOptions.MaxDurationSeconds),
        nameof(InsistentOptions.RampStartPercent)
    };

    // Null for one that can be kept.
    public static string? Refusal(JsonNode insistent) =>
        insistent is JsonObject fields
            ? fields
                .Where(field => _numbers.Contains(field.Key) && field.Value is not null && !IsCount(field.Value))
                .Select(field => $"insistent.{field.Key} must be a whole number of 1 or more, or left out")
                .FirstOrDefault()
            : "insistent must be an object (use {} for the defaults)";

    private static bool IsCount(JsonNode value) =>
        value is JsonValue number && number.TryGetValue<int>(out var count) && count >= 1;
}
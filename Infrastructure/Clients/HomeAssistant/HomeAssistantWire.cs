using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Domain.Contracts;
using JetBrains.Annotations;

namespace Infrastructure.Clients.HomeAssistant;

// What Home Assistant writes, read as what the rest of the app takes.
internal static class HomeAssistantWire
{
    public static HaEntityState ToEntity(HaStateDto dto) => new()
    {
        EntityId = dto.EntityId ?? string.Empty,
        State = dto.State ?? string.Empty,
        Attributes = dto.Attributes ?? new Dictionary<string, JsonNode?>(),
        LastChanged = dto.LastChanged,
        LastUpdated = dto.LastUpdated
    };

    public static HaCalendarEvent ToCalendarEvent(HaCalendarEventDto dto) => new()
    {
        Uid = dto.Uid ?? string.Empty,
        Summary = dto.Summary ?? string.Empty,
        Start = dto.Start?.DateTime ?? dto.Start?.Date ?? string.Empty,
        End = dto.End?.DateTime ?? dto.End?.Date ?? string.Empty,
        AllDay = dto.Start?.DateTime is null && dto.Start?.Date is not null,
        Description = dto.Description,
        Location = dto.Location,
        Rrule = dto.Rrule,
        RecurrenceId = dto.RecurrenceId
    };

    public static HaStatisticsRow ToStatisticsRow(JsonObject row) => new()
    {
        Start = DateTimeOffset.FromUnixTimeMilliseconds(row["start"]!.GetValue<long>()),
        End = DateTimeOffset.FromUnixTimeMilliseconds(row["end"]!.GetValue<long>()),
        Mean = Number(row, "mean"),
        Min = Number(row, "min"),
        Max = Number(row, "max"),
        State = Number(row, "state"),
        Sum = Number(row, "sum"),
        Change = Number(row, "change")
    };

    private static double? Number(JsonObject row, string name) =>
        row[name] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;
}

[PublicAPI]
internal sealed record HaStateDto
{
    [JsonPropertyName("entity_id")] public string? EntityId { get; init; }
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("attributes")] public Dictionary<string, JsonNode?>? Attributes { get; init; }
    [JsonPropertyName("last_changed")] public DateTimeOffset? LastChanged { get; init; }
    [JsonPropertyName("last_updated")] public DateTimeOffset? LastUpdated { get; init; }
}

[PublicAPI]
internal sealed record HaServiceDomainDto
{
    [JsonPropertyName("domain")] public string? Domain { get; init; }
    [JsonPropertyName("services")] public Dictionary<string, HaServiceDto>? Services { get; init; }
}

[PublicAPI]
internal sealed record HaServiceDto
{
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("fields")] public Dictionary<string, HaServiceFieldDto>? Fields { get; init; }
    [JsonPropertyName("target")] public JsonNode? Target { get; init; }
}

[PublicAPI]
internal sealed record HaCalendarEventDto
{
    [JsonPropertyName("uid")] public string? Uid { get; init; }
    [JsonPropertyName("summary")] public string? Summary { get; init; }
    [JsonPropertyName("start")] public HaCalendarInstantDto? Start { get; init; }
    [JsonPropertyName("end")] public HaCalendarInstantDto? End { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("location")] public string? Location { get; init; }
    [JsonPropertyName("rrule")] public string? Rrule { get; init; }
    [JsonPropertyName("recurrence_id")] public string? RecurrenceId { get; init; }
}

// The calendars endpoint writes an instant as {"dateTime": "..."} or, all-day, {"date": "..."}.
[PublicAPI]
internal sealed record HaCalendarInstantDto
{
    [JsonPropertyName("dateTime")] public string? DateTime { get; init; }
    [JsonPropertyName("date")] public string? Date { get; init; }
}

[PublicAPI]
internal sealed record HaServiceFieldDto
{
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("required")] public bool? Required { get; init; }
    [JsonPropertyName("example")] public JsonNode? Example { get; init; }
    [JsonPropertyName("selector")] public JsonNode? Selector { get; init; }
}

internal sealed record HaHistoryPointDto
{
    public string? State { get; init; }
    public DateTimeOffset? LastChanged { get; init; }
}
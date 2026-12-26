using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Domain.Contracts;

namespace Domain.DTOs.FileSystem;

// Single source of truth for fs_* success-payload serialization and validation.
// Producers serialize through SerializerOptions (camelCase, omit nulls). The agent
// boundary and the conformance tests validate through ValidationOptions (strict:
// unknown members and missing required members both fail).
public static class FsResultContract
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static readonly JsonSerializerOptions ValidationOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static readonly IReadOnlyDictionary<string, Type> ResultTypes =
        FileSystemOperations.All.ToDictionary(o => o.ToolName, o => o.ResultType, StringComparer.Ordinal);

    public static JsonNode ToNode<T>(T value) =>
        JsonSerializer.SerializeToNode(value, SerializerOptions)
        ?? throw new InvalidOperationException($"Failed to serialize {typeof(T).Name}");

    // An answer read as the shape it claims, or null: only that exact shape parses, so another tool's result that
    // happens to carry its fields is never mistaken for one.
    public static T? Read<T>(JsonNode? answer) where T : class
    {
        try
        {
            return answer?.Deserialize<T>(ValidationOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool TryValidate(string toolName, JsonNode payload, out string? error)
    {
        error = null;
        // Fail closed: a name nobody recognises is a typo, and passing it would skip the check
        // this method exists to perform.
        if (!ResultTypes.TryGetValue(toolName, out var type))
        {
            error = $"Unknown filesystem tool '{toolName}'.";
            return false;
        }

        try
        {
            payload.Deserialize(type, ValidationOptions);
            return true;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
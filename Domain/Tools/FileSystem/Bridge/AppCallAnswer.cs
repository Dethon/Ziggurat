using System.Text.Json.Nodes;
using Domain.DTOs;

namespace Domain.Tools.FileSystem.Bridge;

// What a read or a write answers: the tool's result (a value or its envelope), what a run did, or a file's bytes.
public abstract record AppCallAnswer
{
    private AppCallAnswer() { }

    public sealed record Json(JsonNode Node) : AppCallAnswer
    {
        public bool IsRefusal => Node is JsonObject { } result && result["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var value) && !value;
    }

    public sealed record Bytes(byte[] Content) : AppCallAnswer;

    public static AppCallAnswer Of(JsonNode node) => new Json(node);

    public static AppCallAnswer Refused(ToolErrorResult error) => new Json(error.ToNode());
}
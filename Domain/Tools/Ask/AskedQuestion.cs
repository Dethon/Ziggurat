using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.WebChat;

namespace Domain.Tools.Ask;

// A model writes its question out and then asks it by the call, in the same words (every turn of a
// free model's, by hand; telling it not to in the tool's description moved nothing). The call is what
// shows the person the question, so a channel drops words that only repeat it.
public static class AskedQuestion
{
    // The question a call asks the person, when the call is the model's own question for them.
    public static string? Of(ToolCallStep call)
    {
        if (call.Name != AskPersonTool.Callable || call.Arguments is not { Length: > 0 } arguments)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(arguments)?["question"] is JsonValue question
                   && question.TryGetValue<string>(out var asked)
                ? asked
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsOnlyRepeatedBy(string question, string? words) =>
        string.Equals(words?.Trim(), question.Trim(), StringComparison.OrdinalIgnoreCase);
}
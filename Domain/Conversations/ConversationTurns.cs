using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Extensions;
using Domain.Json;
using Domain.Prompts;
using Domain.Skills;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

public sealed record ConversationTurn(string FileName, DateTimeOffset? AskedAt, string Text);

// A conversation written out for its own model to look things up in, a text a turn: what was said as the model was sent
// it, each call with what it answered, and the reply. Of what the line holds it leaves out what is no part of that or
// would only be found twice: reasoning, a skill's text, which stays before the model (CompactedConversation), what an
// earlier look into the conversation found, Continue's hidden ask, and a summary the person asked for.
public static class ConversationTurns
{
    public static IReadOnlyList<ConversationTurn> Of(IReadOnlyList<ChatMessage> line, TimeZoneInfo zone) =>
    [
        .. Split(line)
            .Where(turn => !turn[0].IsCompaction())
            .Select(turn => (Asked: turn[0].GetTimestamp(), Text: string.Join("\n\n", turn.SelectMany((m, at) => Told(m, turn, at, zone)))))
            .Where(turn => turn.Text.Length > 0)
            .Select((turn, at) => new ConversationTurn($"{at + 1:0000}.md", turn.Asked, turn.Text.ReplaceLineEndings("\n")))
    ];

    // Messages that open a turn together are one turn's.
    private static IEnumerable<IReadOnlyList<ChatMessage>> Split(IReadOnlyList<ChatMessage> line)
    {
        List<int> starts = [.. Enumerable.Range(0, line.Count).Where(at => at == 0 || Begins(line[at - 1], line[at]))];
        return starts.Zip(starts.Skip(1).Append(line.Count), (from, to) => line.Skip(from).Take(to - from).ToList());
    }

    private static bool Begins(ChatMessage before, ChatMessage message) =>
        Transcript.StartsPersonsTurn(message)
        && (!Transcript.StartsPersonsTurn(before) || before.IsCompaction() || message.IsCompaction());

    private static IEnumerable<string> Told(ChatMessage message, IReadOnlyList<ChatMessage> turn, int at, TimeZoneInfo zone)
    {
        var said = Transcript.TextOf(message);
        return message switch
        {
            { Role: var role } when role == ChatRole.User && !message.IsContinuation() => Asked(message, said, zone),
            { Role: var role } when role == ChatRole.Assistant =>
            [
                .. string.IsNullOrWhiteSpace(said) ? Array.Empty<string>() : [$"[You]\n{said}"],
                .. message.Contents.OfType<FunctionCallContent>().SelectMany(call => Called(call, turn.Skip(at + 1)))
            ],
            _ => []
        };
    }

    private static IEnumerable<string> Asked(ChatMessage message, string said, TimeZoneInfo zone)
    {
        var attached = message.GetAttachments() is { Count: > 0 } files
            ? $"\n[Attached: {string.Join(", ", files.Select(file => file.FileName))}]"
            : "";
        var asked = message.IsMainChatsNews() ? SideChatPrompt.News : $"{TurnDecoration.Prefix(message, zone)}{said}{attached}";
        return string.IsNullOrWhiteSpace(asked) ? [] : [asked];
    }

    private static IEnumerable<string> Called(FunctionCallContent call, IEnumerable<ChatMessage> after)
    {
        yield return $"[You called {call.Name}]\n{Arguments(call)}".TrimEnd();

        // The next under its id: some providers number their calls afresh in every reply.
        var answer = after.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).FirstOrDefault(r => r.CallId == call.CallId);
        yield return answer is null
            ? $"[{call.Name} has not answered]"
            : $"[{call.Name} answered]\n{Answered(call, ToolResult.Of(answer))}".TrimEnd();
    }

    private static string Answered(FunctionCallContent call, ToolResult answer) =>
        ConversationFileSystem.IsLookedInBy(call) ? "(found in this conversation)"
        : answer.Json is { } json ? ReadableJson.Of(json)
        : SkillLoadTool.IsSkillsText(call, answer.Text) ? "(the skill's text)"
        : answer.Text;

    private static string Arguments(FunctionCallContent call) =>
        call.Arguments is { Count: > 0 } arguments
            ? ReadableJson.Of(new JsonObject(arguments.Select(a => KeyValuePair.Create(a.Key, Written(a.Value)))))
            : "";

    private static JsonNode? Written(object? value) => JsonNode.Parse(HalfCharacters.Replaced(
        value is JsonElement json ? json.GetRawText() : JsonSerializer.Serialize(value, AIJsonUtilities.DefaultOptions)));
}
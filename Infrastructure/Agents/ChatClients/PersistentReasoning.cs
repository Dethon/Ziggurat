using System.ClientModel.Primitives;
using System.Text.Json.Nodes;
using Domain.DTOs.Channel;
using Domain.Prompts;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Infrastructure.Agents.ChatClients;

// A request whose effort is `persistent`, said as each host takes persistent reasoning (GPT 6.3 Astra's;
// in beta at OpenAI, probed on both 2026-12-14). The client writes the effort by that name only for a
// model said to take it (OpenRouterChatClient), so nothing here asks which model it is.
//
// OpenRouter passes on OpenAI's API shape: no effort, a deadline in its place, and OpenAI's own clock
// among the tools. Its answer carries items of its own (the deadline, the time, each look at the clock),
// which the adapter would send back inside the turn that got them and the store keeps none of. OpenAI
// refuses a request with an answer in it and no deadline before it, as it refuses one with a deadline
// in it that asks for no persistent reasoning, and the deadline it checks is the one the request
// states, not one it remembers. So the client keeps none of those items (IsOfAnAnswer), and a
// persistent request restates a deadline first, the same every time, and renews it last, which makes
// the one in force a day from that request. Everything between is as it was sent before, so the
// cached prompt holds (99% reused over four tool rounds, as with every item kept).
//
// A ChatGPT plan refuses that shape (no clock among its tools) and takes an effort it calls `disabled`,
// as Codex sends it, for a model it lists `persistent` for. Nothing there keeps a deadline or tells
// the time, so the host does, as Codex's does on a plan: both as the developer's, the deadline ahead
// of the turn's note (PersistentTurnNote) and the time as the last item of every request. The
// deadline is a day from the start of the half day the request falls in: each request of twelve
// hours restates the same one, which keeps the prompt cached before it, and it moves on by itself, so
// it binds no more than OpenRouter's does. The time is said on the sent body alone: nothing stores
// it, and the next request says its own in the same place.
internal static class PersistentReasoning
{
    private const string Deadline = "24h";
    private const string OnAPlan = "disabled";
    private static readonly TimeSpan _budget = TimeSpan.FromHours(24);
    private static readonly TimeSpan _renewedEvery = TimeSpan.FromHours(12);

    private static readonly string[] _ofAnAnswer = ["reasoning_deadline", "current_time_reminder", "clock_call", "clock_call_output"];

    private static bool AskedBy(JsonObject body) => EffortOf(body) == AgentConfigPatch.PersistentEffort;

    public static string OnPlan(string effort) => effort == AgentConfigPatch.PersistentEffort ? OnAPlan : effort;

    // A plan's input for a request at this effort: as it is unless the effort is persistent.
    public static IReadOnlyList<JsonNode> OnPlan(string effort, IReadOnlyList<JsonNode> input, DateTimeOffset now)
    {
        if (effort != AgentConfigPatch.PersistentEffort)
        {
            return input;
        }

        var halfDay = new DateTimeOffset(now.UtcTicks - now.UtcTicks % _renewedEvery.Ticks, TimeSpan.Zero);
        var note = input.ToList().FindLastIndex(IsTheTurnsNote);
        return
        [
            .. input.Take(Math.Max(note, 0)),
            .. note < 0 ? Array.Empty<JsonNode>() : [Developers(PersistentPrompt.Budget(halfDay + _budget))],
            .. input.Skip(Math.Max(note, 0)),
            Developers(PersistentPrompt.Time(now))
        ];
    }

    private static bool IsTheTurnsNote(JsonNode item) =>
        item is JsonObject message && Said(message["role"]) == "user"
        && message["content"] is JsonArray { Count: > 0 } parts && parts[0] is JsonObject first
        && Said(first["text"])?.StartsWith(PersistentTurnNote.Lead, StringComparison.Ordinal) == true;

    private static JsonObject Developers(string text) => new()
    {
        ["type"] = "message",
        ["role"] = "developer",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text })
    };

    private static string? Said(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // Whether this is one of the items a persistent answer alone carries, which the adapter hands on as
    // a content of no kind, holding the item.
    public static bool IsOfAnAnswer(AIContent content) =>
        content.GetType() == typeof(AIContent) && content.RawRepresentation is ResponseItem item
        && JsonNode.Parse(ModelReaderWriter.Write(item).ToString()) is JsonObject written
        && written["type"] is JsonValue value && value.TryGetValue<string>(out var type) && _ofAnAnswer.Contains(type);

    public static void AsOpenRouter(JsonObject body)
    {
        if (!AskedBy(body))
        {
            return;
        }

        var reasoning = (JsonObject)body["reasoning"]!;
        reasoning.Remove("effort");
        reasoning["experimental"] = Setting()["experimental"]!.DeepClone();
        body["tools"] = new JsonArray([.. Items(body["tools"]), new JsonObject { ["type"] = "clock" }]);
        if (body["input"] is JsonArray input)
        {
            body["input"] = new JsonArray(
            [
                // Past, so nothing is read from it but that persistent reasoning was on from the start.
                new JsonObject
                {
                    ["type"] = "reasoning_deadline", ["id"] = "rd_restated", ["deadline"] = "2026-01-01T00:00:00Z", ["reason"] = "activated"
                },
                .. Items(input),
                new JsonObject { ["type"] = "configuration_update", ["reasoning"] = Setting() }
            ]);
        }
    }

    private static JsonObject Setting() =>
        new() { ["experimental"] = new JsonObject { ["persistent"] = new JsonObject { ["deadline"] = Deadline } } };

    private static IEnumerable<JsonNode?> Items(JsonNode? array) => (array as JsonArray ?? []).Select(item => item?.DeepClone());

    private static string? EffortOf(JsonObject body) => body["reasoning"] is JsonObject reasoning ? Said(reasoning["effort"]) : null;
}
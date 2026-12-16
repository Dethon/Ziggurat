using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Infrastructure.Agents.ChatClients;

// The instructions of a request, for a model that reads the field after the conversation. OpenAI's do
// from GPT-6.2 on ("Prompt caching", 2026-12): `instructions` goes after the input, past anything
// cached, and is billed uncached on every request however often it is the same, which for Jonas was
// 10,006 tokens on each call of a loop (prod, 2026-12-16). Said as the developer's first message, as
// the guide asks, they are cached with the rest: the second call of a probe missed 3 tokens where it
// had missed all of them, on OpenAI and Azure, and 2 on Bedrock.
//
// Told by the model's version, as the guide tells it, so the next one needs no entry here. Any other
// model keeps the field: it caches it, and not every host takes a developer's message.
internal static partial class LeadingInstructions
{
    private static readonly Version _readsThemLastFrom = new(6, 2);

    // Before anything is put ahead of the conversation, so that stays ahead of these.
    public static void Apply(JsonObject body)
    {
        if (!ReadsThemLast(Text(body["model"])) || Text(body["instructions"]) is not { Length: > 0 } instructions
            || body["input"] is not JsonArray input)
        {
            return;
        }

        body.Remove("instructions");
        input.Insert(0, new JsonObject
        {
            ["type"] = "message",
            ["role"] = "developer",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = instructions })
        });
    }

    private static bool ReadsThemLast(string? model) =>
        model is not null && GptVersion().Match(model) is { Success: true } match
        && new Version(Number(match.Groups["major"]), Number(match.Groups["minor"])) >= _readsThemLastFrom;

    private static int Number(Group digits) => digits.Success ? int.Parse(digits.ValueSpan, CultureInfo.InvariantCulture) : 0;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // `openai/gpt-6.3-astra`, and OpenRouter's `~openai/…-latest` aliases. Three digits at most: a
    // longer number is no version.
    [GeneratedRegex(@"^~?openai/gpt-(?<major>\d{1,3})(\.(?<minor>\d{1,3}))?(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex GptVersion();
}
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// How a conversation's messages are written down and read back, by whoever keeps them. A tool's answer is
// kept as an `object`, and a plain serializer reads any of those back as JSON whatever it was: the words of
// an MCP server then went to the model as a quoted JSON string from the next turn on, its content parts as
// the JSON they are kept as, and the provider's cached prompt ended at the first of them. So an answer is
// read back in the shape its turn had it, and nothing past here knows it was ever kept.
//
// A string is a string, and an object or a list that names its type as MEAI's content does is that content.
// JSON a tool of the agent's own answered reads back as JSON; where it would be taken for one of those (a
// tool that returns text answers a JSON string, which goes to the model quoted), it is kept under OwnJson.
// In a history from before that, such an answer reads back as its words.
public static class ConversationJson
{
    private const string OwnJson = "$json";
    private const string PartType = "$type";

    public static JsonSerializerOptions Options { get; } = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { KeepAnswersShapes } }
    };

    private static void KeepAnswersShapes(JsonTypeInfo type)
    {
        if (type.Type == typeof(FunctionResultContent))
        {
            type.Properties.Single(p => p.Name == nameof(FunctionResultContent.Result)).CustomConverter = new AnswerConverter();
        }
    }

    private sealed class AnswerConverter : JsonConverter<object?>
    {
        public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var kept = JsonElement.ParseValue(ref reader);
            return kept.ValueKind switch
            {
                JsonValueKind.String => kept.GetString(),
                JsonValueKind.Object when kept.TryGetProperty(OwnJson, out var own) => own,
                JsonValueKind.Object when IsPart(kept) => Parts<AIContent>(kept, options),
                JsonValueKind.Array when AreParts(kept) => Parts<List<AIContent>>(kept, options),
                _ => kept
            };
        }

        public override void Write(Utf8JsonWriter writer, object? answer, JsonSerializerOptions options)
        {
            switch (answer)
            {
                case null:
                    writer.WriteNullValue();
                    break;
                case string words:
                    writer.WriteStringValue(words);
                    break;
                case AIContent part:
                    JsonSerializer.Serialize(writer, part, options);
                    break;
                case IEnumerable<AIContent> parts:
                    JsonSerializer.Serialize(writer, parts, options);
                    break;
                default:
                    WriteOwn(writer, answer as JsonElement? ?? JsonSerializer.SerializeToElement(answer, AIJsonUtilities.DefaultOptions));
                    break;
            }
        }

        private static void WriteOwn(Utf8JsonWriter writer, JsonElement own)
        {
            if (ReadsBackAsItself(own))
            {
                own.WriteTo(writer);
                return;
            }

            writer.WriteStartObject();
            writer.WritePropertyName(OwnJson);
            own.WriteTo(writer);
            writer.WriteEndObject();
        }

        private static bool ReadsBackAsItself(JsonElement own) => own.ValueKind switch
        {
            JsonValueKind.String or JsonValueKind.Null => false,
            JsonValueKind.Object => !IsPart(own) && !own.TryGetProperty(OwnJson, out _),
            JsonValueKind.Array => !AreParts(own),
            _ => true
        };

        private static bool IsPart(JsonElement kept) =>
            kept.ValueKind == JsonValueKind.Object && kept.TryGetProperty(PartType, out _);

        private static bool AreParts(JsonElement kept) =>
            kept.GetArrayLength() > 0 && kept.EnumerateArray().All(IsPart);

        // Content of a kind this build does not know is still what the history says, as JSON.
        private static object Parts<T>(JsonElement kept, JsonSerializerOptions options) where T : class
        {
            try
            {
                return kept.Deserialize<T>(options) ?? (object)kept;
            }
            catch (JsonException)
            {
                return kept;
            }
        }
    }
}
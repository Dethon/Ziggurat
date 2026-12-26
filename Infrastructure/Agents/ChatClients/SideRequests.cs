using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Domain.DTOs;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

// Who a side request is made for: whoever pays, and the person and the agent its cost is listed under.
public sealed record SideAsker(ModelPayer Payer, string UserId, string? AgentId = null);

// A question asked the same way every time: what the model is told, and the shape its answer is asked for in.
public sealed class SideQuestion<TAnswer>(string instructions, JsonNamingPolicy enumNames) where TAnswer : class
{
    private readonly JsonSerializerOptions _reading = new(Json(enumNames))
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { MakeEveryPropertyOptional } }
    };

    internal ChatOptions Options { get; } = new()
    {
        Instructions = instructions,
        ResponseFormat = ChatResponseFormat.ForJsonSchema<TAnswer>(serializerOptions: Json(enumNames))
    };

    // What an answer in the right shape still has to say to be one.
    public Func<TAnswer, bool> Answers { get; init; } = _ => true;

    // Null for what is no answer: prose, nothing at all, one cut off part way.
    internal TAnswer? Read(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<TAnswer>(WithoutFences(text), _reading) is { } answer && Answers(answer)
                ? answer
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonSerializerOptions Json(JsonNamingPolicy enumNames) => new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(enumNames) }
    };

    // The schema tells the model that a field is required. Reading the answer back must not enforce that: a
    // model still drops a field now and then, and a required-property failure throws away the whole answer
    // instead of the one item that came back incomplete.
    private static void MakeEveryPropertyOptional(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (var property in typeInfo.Properties)
        {
            property.IsRequired = false;
        }
    }

    private static string WithoutFences(string text)
    {
        var json = text.Trim();
        if (!json.StartsWith("```", StringComparison.Ordinal))
        {
            return json;
        }

        var firstNewline = json.IndexOf('\n');
        var lastFence = json.LastIndexOf("```", StringComparison.Ordinal);
        return firstNewline >= 0 && lastFence > firstNewline
            ? json[(firstNewline + 1)..lastFence].Trim()
            : json;
    }
}

// A model that was asked twice and gave no answer that could be read.
public sealed class UnreadableAnswerException(bool cutShort)
    : Exception(cutShort ? "The model's answer was cut short" : "The model's answer could not be read");

// A model asked on somebody's behalf with no turn behind it: a turn has whoever sent it to name who is billed,
// and a person reading who sees what went wrong. Here the asker is named, and it ends in an answer or a throw:
// UnreadableAnswerException, or whatever kept the request from being answered, a refusal of the household's own
// key in the words a turn has for one (TurnRefusedException). No answer is never handed back as an empty one, which reads as "nothing
// to say" and is written over what was known.
public sealed class SideRequests(Func<ModelPayer, IChatClient> clients, ILogger<SideRequests>? logger = null)
{
    private const int Asks = 2;

    public async Task<TAnswer> AskAsync<TAnswer>(
        SideAsker asker, SideQuestion<TAnswer> question, ChatMessage about, CancellationToken ct) where TAnswer : class
    {
        about.SetAccountId(asker.UserId);
        if (asker.AgentId is { } agentId)
        {
            about.SetAgentId(agentId);
        }

        for (var ask = 1; ; ask++)
        {
            var response = await clients(asker.Payer).GetResponseAsync([about], question.Options, ct);
            if (question.Read(response.Text) is { } answer)
            {
                return answer;
            }

            logger?.LogWarning("Failed to parse a {Question} for user {UserId}, asked {Asked} of {Asks} times: {Response}",
                typeof(TAnswer).Name, asker.UserId, ask, Asks, response.Text.Length > 200 ? response.Text[..200] : response.Text);
            if (ask == Asks)
            {
                throw new UnreadableAnswerException(response.FinishReason == ChatFinishReason.Length);
            }
        }
    }
}
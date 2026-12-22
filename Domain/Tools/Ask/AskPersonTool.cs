using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Domain.Tools.Ask;

// The model's question for the person its turn acts for, asked while the turn runs and answered as
// the call's result. Offered to an agent a person talks to, never to a worker: a worker's person is
// the agent that spawned it, which it answers by its result.
public static class AskPersonTool
{
    public const string Name = "ask";

    public static readonly string Callable = $"domain__person__{Name}";

    public const string ToolDescription =
        """
        Asks the person a question now and waits for their answer, which is this call's result.
        Use it when the work cannot go on well without a decision or a fact only they have, and a wrong guess would cost them more than the wait.
        Ask one thing, short enough to read at a glance. Offer `choices` when the answers are few and known: they tap one, or write something else.
        Answered `"answered": false` when nobody could be asked or nobody answered: go on by your own judgment and say what you assumed, except where the question was whether to do what costs money or cannot be undone: leave that undone and end with the question.
        """;

    public static AIFunction Create() => FootprintDeclaration.Declared(
        AIFunctionFactory.Create(RunAsync, new AIFunctionFactoryOptions { Name = Callable, Description = ToolDescription }),
        CallFootprint.Nothing);

    private static async Task<JsonNode> RunAsync(
        [Description("The question, as the person will read it")] string question,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken,
        [Description("Up to six short answers to offer; omit for an open question")] string[]? choices = null)
    {
        var questions = arguments.Context?.TryGetValue(PersonQuestions.ContextKey, out var found) == true
                        && found is PersonQuestions given
            ? given
            : PersonQuestions.Nobody;
        IReadOnlyList<string> offered =
        [
            .. (choices ?? []).Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxChoices)
        ];

        return await questions.AskAsync(question, offered, cancellationToken) is { } answer
            ? new JsonObject { ["answered"] = true, ["answer"] = answer }
            : new JsonObject
            {
                ["answered"] = false,
                ["message"] = "Nobody answered: there was nobody to ask, or they did not answer. If you asked before something that costs money or cannot be undone, do not do it: end your reply with what it is and the question. Otherwise go on by your own judgment and say what you assumed."
            };
    }

    public const int MaxChoices = 6;
}
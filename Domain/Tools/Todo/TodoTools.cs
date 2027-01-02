using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Conversations;
using Microsoft.Extensions.AI;

namespace Domain.Tools.Todo;

// The to-do list an agent keeps of its own work (TodoList), written whole and read back. Offered to every
// agent that runs tools, a worker among them, whatever its features (the user's decision, 2027-01-02), so the
// person sees on the page what is done and what is left. It does not make a model do more of a long request:
// measured that day, DeepSeek V4.1 Flash and Mistral 5 Flash did all but a stray part of requests of up to 63
// with it and without it (the research tier's "parts"), and the calls that keep the list cost time and money. So
// it is for long, complex work alone (the user's decision, the same day), which the description says, where the
// call is decided.
//
// Whole and not item by item: one call takes an item up, finishes another and adds a third, there are no ids
// to go stale, and the list is what the latest call says. What that risks, an item forgotten rather than
// dropped, the answer names.
public static class TodoTools
{
    private const string Prefix = "domain__todo__";

    public const string Write = Prefix + "todo_write";

    public const string Read = Prefix + "todo_read";

    public const string TodosParameter = "todos";

    public static readonly IReadOnlyList<string> Names = [Write, Read];

    public const string WriteDescription =
        """
        Keeps your own to-do list of the work you were asked for. Each call replaces the whole list: send every item, changed or not. One you leave out is removed, and an empty list clears it.
        Only for long, complex work: several stages, or many parts, that you expect to take more than about ten tool calls. Anything shorter goes without a list, even when it has a few parts or came as a list: a question, a single action, a handful of quick ones. If you are not sure, start without one, and write it if the work turns out long.
        Write it before the work, with every part that is left on it, in the order you will do them.
        Mark an item `in_progress` as you start it and `completed` as soon as it is done and checked, in the same message as your next call, never several at the end. Add what you find has to be done as well.
        Before you end your reply, go over the list: what is not `completed` is done now, or the reply says why it is not.
        The person sees the list as it changes: do not repeat it in your words.
        """;

    public const string ReadDescription =
        """
        Reads back your to-do list as you last wrote it in this conversation. Use it when the list is no longer in front of you, or is so far back that you are not sure of it, before you write it again.
        """;

    public static IReadOnlyList<AIFunction> Create() =>
    [
        Declared(WriteList, Write, WriteDescription),
        Declared(ReadList, Read, ReadDescription)
    ];

    // Nothing another call touches, so it runs beside the next piece of work in the same message.
    private static AIFunction Declared(Delegate run, string name, string description) => FootprintDeclaration.Declared(
        AIFunctionFactory.Create(run, new AIFunctionFactoryOptions { Name = name, Description = description }),
        CallFootprint.Nothing);

    private static JsonNode WriteList(
        [Description("The whole list, in the order the items are to be done")] TodoEntry?[] todos,
        AIFunctionArguments arguments)
    {
        var (list, problem) = TodoList.From(todos);
        if (list is null)
        {
            return ToolError.Create(
                ToolError.Codes.InvalidArgument, problem!, hint: "The list is as it was. Send the whole list again, corrected.");
        }

        var kept = list.Items.Select(i => i.Content).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = (TodoList.LatestIn(ConversationSoFar.Of(arguments)) ?? TodoList.Empty).Items
            .Where(i => !i.IsFinished && !kept.Contains(i.Content))
            .Select(i => i.Content)
            .ToList();
        var answer = new JsonObject { ["completed"] = list.Finished, ["unfinished"] = list.Items.Count - list.Finished };
        if (removed.Count > 0)
        {
            answer["removedUnfinished"] = new JsonArray([.. removed.Select(content => JsonValue.Create(content))]);
        }

        return answer;
    }

    private static JsonNode ReadList(AIFunctionArguments arguments) =>
        TodoList.LatestIn(ConversationSoFar.Of(arguments)) is { } list
            ? new JsonObject { [TodosParameter] = list.ToJson() }
            : new JsonObject { [TodosParameter] = new JsonArray(), ["message"] = "You have written no list in this conversation." };
}
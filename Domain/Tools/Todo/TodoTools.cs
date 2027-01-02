using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Conversations;
using Microsoft.Extensions.AI;

namespace Domain.Tools.Todo;

// The to-do list an agent keeps of its own work (TodoList), written whole and read back. Offered to every
// agent that runs tools, a worker among them, whatever its features (the user's decision, 2027-01-02), so the
// person sees on the page what is done and what is left. It does not make a model do more of a long request:
// measured that day, DeepSeek V4.1 Flash and Mistral 5 Flash did all but a stray part of requests of up to 63
// with it and without it (the research tier's "parts", the list then sent whole at every change), and the calls
// that keep the list cost time and money. So it is for long, complex work alone (the user's decision, the same
// day), which the description says, where the call is decided.
//
// Written once and then changed item by item (the user's decision, the same day): a list sent whole each time has
// to be held in mind and copied out again, unfinished parts and all, to say that one thing is done. One call takes
// an item up, finishes another and adds a third, so a change is one call however much it changes. Its answer is the
// whole list, which is where the numbers the next call names are read.
public static class TodoTools
{
    private const string Prefix = "domain__todo__";

    public const string Write = Prefix + "todo_write";

    public const string Read = Prefix + "todo_read";

    public const string TodosParameter = "todos";

    public const string ReplaceParameter = "replace";

    public static readonly IReadOnlyList<string> Names = [Write, Read];

    public const string WriteDescription =
        """
        Keeps your own to-do list of the work you were asked for.
        Only for long, complex work: several stages, or many parts, that you expect to take more than about ten tool calls. Anything shorter goes without a list, even when it has a few parts or came as a list: a question, a single action, a handful of quick ones. If you are not sure, start without one, and write it if the work turns out long.
        Write it before the work, with every part that is left, in the order you will do them. The answer is the list with a number for each item.
        From then on send only what changes, by its number, one item or several in the same call: `{"todos": [{"item": 1, "status": "completed"}, {"item": 2, "status": "in_progress"}]}`. What you do not send stays as it is. An item without a number is added at the end.
        To write the list anew, in another order or for other work, send all of it with `replace` true.
        Mark an item `in_progress` as you start it and `completed` once it is done and checked, in the same message as your next piece of work. Add what you find has to be done as well.
        Before you end your reply, go over the list: what is not `completed` is done now, or the reply says why it is not.
        The person sees the list as it changes: do not repeat it in your words.
        """;

    public const string ReadDescription =
        """
        Reads back your to-do list, with the number of each item. Every `todo_write` already answers with it: use this when that answer is no longer in front of you, or is so far back that you are not sure of it.
        """;

    public static IReadOnlyList<AIFunction> Create() =>
    [
        Declared(WriteList, Write, WriteDescription),
        Declared(ReadList, Read, ReadDescription)
    ];

    // Nothing another call touches, so it runs beside the next piece of work in the same message; a second change in
    // that message reads the first off the message itself (TodoList.Before).
    private static AIFunction Declared(Delegate run, string name, string description) => FootprintDeclaration.Declared(
        AIFunctionFactory.Create(run, new AIFunctionFactoryOptions { Name = name, Description = description }),
        CallFootprint.Nothing);

    private static JsonNode WriteList(
        [Description("The items that are new or change, in the order they are to be done; with `replace`, the whole list")]
        TodoEntry?[] todos,
        AIFunctionArguments arguments,
        [Description("Whether these take the place of the whole list. False to change the list as it stands.")]
        bool replace = false)
    {
        var before = TodoList.Before(ConversationSoFar.Of(arguments)) ?? TodoList.Empty;
        var (list, problem) = before.Written(todos, replace);
        if (list is null)
        {
            return ToolError.Create(
                ToolError.Codes.InvalidArgument, problem!, hint: "The list is as it was. Send the call again, corrected.");
        }

        var answer = new JsonObject { [TodosParameter] = list.ToJson() };
        var kept = list.Items.Select(i => i.Content).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var forgotten = replace ? before.Items.Where(i => !i.IsFinished && !kept.Contains(i.Content)).ToList() : [];
        if (forgotten.Count > 0)
        {
            answer["removedUnfinished"] = new JsonArray([.. forgotten.Select(i => JsonValue.Create(i.Content))]);
        }

        return answer;
    }

    private static JsonNode ReadList(AIFunctionArguments arguments) =>
        TodoList.Before(ConversationSoFar.Of(arguments)) is { } list
            ? new JsonObject { [TodosParameter] = list.ToJson() }
            : new JsonObject { [TodosParameter] = new JsonArray(), ["message"] = "You have written no list in this conversation." };
}
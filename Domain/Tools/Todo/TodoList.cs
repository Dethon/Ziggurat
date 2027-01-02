using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;

namespace Domain.Tools.Todo;

public enum TodoStatus
{
    Pending,
    InProgress,
    Completed
}

// Number is what the model names the item by, for as long as the list stands: one taken off leaves the others theirs.
public sealed record TodoItem(int Number, string Content, TodoStatus Status)
{
    public bool IsFinished => Status == TodoStatus.Completed;
}

// An item as the model writes it: a new one, or what changes of one on the list. The status is a word and not the
// enum, so that one it makes up is answered with the words there are rather than with a failure to read the call.
public sealed record TodoEntry(
    [property: Description("The number of an item on the list, to change it. None for a new item.")]
    int? Item = null,
    [property: Description("What is to be done, in a few words. Left out, an item keeps its words.")]
    string? Content = null,
    [property: Description("How far it is, or `removed` to take it off the list. Left out, an item stays as it is and a new one is `pending`."),
               AllowedValues(TodoList.Pending, TodoList.InProgress, TodoList.Completed, TodoList.Removed)]
    string? Status = null);

// The to-do list an agent keeps of its own work. It is nowhere but in the conversation: every call that changes it
// is answered with the whole of it, and the list is what the latest of those answers says, so it goes with that
// answer when the conversation is edited, rerolled or forked, and every reader (the tools, a summary, the page)
// reads it by the same rule. A call not answered yet has changed nothing but for what comes before its answer: the
// calls after it in the same message (Before), and the page while it is out (After).
public sealed record TodoList(IReadOnlyList<TodoItem> Items)
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
    public const string Removed = "removed";

    // A list past these is no list a person follows, and every answer gives the whole of it.
    public const int MaxItems = 50;
    public const int MaxContentLength = 200;

    public static readonly TodoList Empty = new([]);

    public int Finished => Items.Count(i => i.IsFinished);

    // The list once these are written on it, or why they cannot be: all of them or none. An entry is the item of the
    // list with its number, or else with its words, and a new one where the list holds neither: a model numbers a new
    // list itself. Replaced, the list is the entries alone, in their order and numbered anew. One it keeps may be
    // named by its number and no more; beside words, a number there is the new list's own.
    //
    // A loop: an entry is read against what the ones before it left.
    public (TodoList? List, string? Problem) Written(IReadOnlyList<TodoEntry?>? entries, bool replace)
    {
        if (entries is null || (entries.Count == 0 && !replace))
        {
            return (null, "There is no item in `todos`. To clear the list, send it empty with `replace` true.");
        }

        List<TodoItem> items = replace ? [] : [.. Items];
        var next = replace ? 1 : Items.Select(i => i.Number).DefaultIfEmpty().Max() + 1;
        foreach (var entry in entries)
        {
            var words = entry?.Content?.Trim() is { Length: > 0 } said ? said : null;
            var standing = replace ? Items : items;
            var numbered = replace && words is not null ? null : standing.FirstOrDefault(i => i.Number == entry?.Item);
            var known = numbered ?? standing.FirstOrDefault(i => string.Equals(i.Content, words, StringComparison.OrdinalIgnoreCase));
            var removed = IsRemoved(entry?.Status);
            if (known is null && (words is null || removed))
            {
                return (null, NotListed(entry?.Item, words));
            }

            if (words is { Length: > MaxContentLength })
            {
                return (null, $"An item of {words.Length} characters is too long: it holds {MaxContentLength}. Say it in a few words.");
            }

            var status = string.IsNullOrWhiteSpace(entry!.Status) ? known?.Status ?? TodoStatus.Pending : StatusOf(entry.Status);
            if (status is null && !removed)
            {
                return (null, $"'{entry.Status}' is no status. It is one of `{Pending}`, `{InProgress}`, `{Completed}` and `{Removed}`.");
            }

            if (known is null || replace)
            {
                items.AddRange(removed ? [] : [new TodoItem(next++, words ?? known!.Content, status!.Value)]);
            }
            else if (removed)
            {
                items.Remove(known);
            }
            else
            {
                items[items.IndexOf(known)] = known with { Content = words ?? known.Content, Status = status!.Value };
            }
        }

        return items.Count > MaxItems
            ? (null, $"{items.Count} items are too many: a list holds {MaxItems}. Write larger steps.")
            : (new TodoList(items), null);
    }

    // The list as it stands at the end of these messages; none where no call that was answered wrote one.
    public static TodoList? LatestIn(IEnumerable<ChatMessage> messages)
    {
        var contents = messages.SelectMany(m => m.Contents).ToList();
        var writes = contents.OfType<FunctionCallContent>().Where(c => c.Name == TodoTools.Write)
            .Select(c => c.CallId).ToHashSet(StringComparer.Ordinal);
        return contents.OfType<FunctionResultContent>().Reverse()
            .Where(r => writes.Contains(r.CallId))
            .Select(r => In(ToolResult.Of(r).Json))
            .FirstOrDefault(list => list is not null);
    }

    // The list a call finds: as it was last answered, with what the calls ahead of it in its message do to it, which
    // run beside it.
    public static TodoList? Before(ConversationSoFar? call) => call is null
        ? null
        : call.AheadInTheMessage().Where(ahead => ahead.Name == TodoTools.Write)
            .Aggregate(LatestIn(call.Messages), (list, ahead) =>
                (list ?? Empty).After(JsonSerializer.SerializeToNode(ahead.Arguments, AIJsonUtilities.DefaultOptions)) ?? list);

    // The list a call was answered with, off the call as a page holds it; none for any other call, nor for one that
    // was refused or is still out.
    public static TodoList? WrittenBy(ToolCallStep call) =>
        call is { Name: TodoTools.Write, Result: { } answer } ? In(Parsed(answer)) : null;

    // The list as a call that is still out will leave it; none where it will be refused.
    public TodoList? After(ToolCallStep call) => After(Parsed(call.Arguments));

    // The list a tool answered with. Strict about its shape, so no other tool's answer passes for one.
    public static TodoList? In(JsonNode? answer)
    {
        if (EntriesOf(answer) is not { } entries)
        {
            return null;
        }

        var items = entries
            .Select(e => e is { Item: { } number, Content: { Length: > 0 and <= MaxContentLength } content } && StatusOf(e.Status) is { } status
                ? new TodoItem(number, content, status)
                : null)
            .OfType<TodoItem>()
            .ToList();
        return items.Count == entries.Count && items.Count <= MaxItems ? new TodoList(items) : null;
    }

    public JsonArray ToJson() =>
        [.. Items.Select(i => new JsonObject { ["item"] = i.Number, ["content"] = i.Content, ["status"] = WordFor(i.Status) })];

    public static string WordFor(TodoStatus status) => status switch
    {
        TodoStatus.Pending => Pending,
        TodoStatus.InProgress => InProgress,
        TodoStatus.Completed => Completed,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    private TodoList? After(JsonNode? arguments) =>
        EntriesOf(arguments) is { } entries
            ? Written(entries, arguments![TodoTools.ReplaceParameter] is JsonValue said && said.TryGetValue<bool>(out var replace) && replace).List
            : null;

    private string NotListed(int? number, string? words) => (number, words) switch
    {
        (null, null) => "An item says nothing: it needs a `content`, or the number of an item on the list in `item`.",
        (null, _) => $"'{words}' is not on the list.",
        _ when Items.Count == 0 => $"There is no item {number}: the list is empty.",
        _ => $"There is no item {number}. The list's are {string.Join(", ", Items.Select(i => i.Number))}."
    };

    private static bool IsRemoved(string? word) => Plain(word) == Removed;

    private static TodoStatus? StatusOf(string? word) => Plain(word) switch
    {
        "pending" => TodoStatus.Pending,
        "inprogress" => TodoStatus.InProgress,
        "completed" => TodoStatus.Completed,
        _ => null
    };

    // However it is cased and joined: in-progress and inProgress are what a model means by in_progress.
    private static string? Plain(string? word) =>
        word?.Trim().Replace("_", "").Replace("-", "").Replace(" ", "").ToLowerInvariant();

    private static IReadOnlyList<TodoEntry?>? EntriesOf(JsonNode? json)
    {
        try
        {
            return (json as JsonObject)?[TodoTools.TodosParameter]?.Deserialize<TodoEntry?[]>(AIJsonUtilities.DefaultOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonNode? Parsed(string? json)
    {
        try
        {
            return string.IsNullOrEmpty(json) ? null : JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
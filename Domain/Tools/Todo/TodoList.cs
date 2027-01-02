using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;

namespace Domain.Tools.Todo;

public enum TodoStatus
{
    Pending,
    InProgress,
    Completed
}

public sealed record TodoItem(string Content, TodoStatus Status)
{
    public bool IsFinished => Status == TodoStatus.Completed;
}

// An item as the model writes it. The status is a word and not the enum, so that one it makes up is
// answered with the words there are rather than with a failure to read the call.
public sealed record TodoEntry(
    [property: Description("What is to be done, in a few words")]
    string? Content,
    [property: Description("How far it is"), AllowedValues(TodoList.Pending, TodoList.InProgress, TodoList.Completed)]
    string? Status);

// The to-do list an agent keeps of its own work. It is nowhere but in the conversation: the list is what
// the latest call that wrote one says, so it goes with that call when the conversation is edited, rerolled
// or forked, and every reader of a call (the tools, a summary, the page) reads it by the same rule.
public sealed record TodoList(IReadOnlyList<TodoItem> Items)
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";

    // A list past these is no list a person follows, and every rewrite of it is paid for whole.
    public const int MaxItems = 50;
    public const int MaxContentLength = 200;

    public static readonly TodoList Empty = new([]);

    public int Finished => Items.Count(i => i.IsFinished);

    // The items as a list, or why they are none.
    public static (TodoList? List, string? Problem) From(IReadOnlyList<TodoEntry?>? entries)
    {
        if (entries is null)
        {
            return (null, "There is no list in `todos`.");
        }

        if (entries.Count > MaxItems)
        {
            return (null, $"{entries.Count} items are too many: a list holds {MaxItems}. Write larger steps.");
        }

        var items = new List<TodoItem>(entries.Count);
        foreach (var (at, entry) in entries.Index())
        {
            if (entry?.Content?.Trim() is not { Length: > 0 } content)
            {
                return (null, $"Item {at + 1} says nothing in `content`.");
            }

            if (content.Length > MaxContentLength)
            {
                return (null, $"Item {at + 1} is {content.Length} characters long: an item holds {MaxContentLength}. Say it in a few words.");
            }

            if (StatusOf(entry.Status) is not { } status)
            {
                return (null, $"Item {at + 1} has the status '{entry.Status}'. It is one of `{Pending}`, `{InProgress}` and `{Completed}`.");
            }

            items.Add(new TodoItem(content, status));
        }

        return (new TodoList(items), null);
    }

    // The list a call wrote; none for any other call, nor for one that was refused.
    public static TodoList? WrittenBy(FunctionCallContent call) =>
        call.Name == TodoTools.Write && call.Arguments is { } arguments
            ? Parsed(JsonSerializer.SerializeToNode(arguments, AIJsonUtilities.DefaultOptions))
            : null;

    // The same, of a call as a page holds it.
    public static TodoList? WrittenBy(ToolCallStep call)
    {
        if (call.Name != TodoTools.Write || call.Outcome == ToolCallOutcome.Failed || call.Arguments is not { Length: > 0 } arguments)
        {
            return null;
        }

        try
        {
            return Parsed(JsonNode.Parse(arguments));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The list as it stands at the end of these messages; none where no call that was answered wrote one.
    public static TodoList? LatestIn(IEnumerable<ChatMessage> messages)
    {
        var contents = messages.SelectMany(m => m.Contents).ToList();
        var answered = contents.OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet(StringComparer.Ordinal);
        return contents.OfType<FunctionCallContent>().Reverse()
            .Where(c => answered.Contains(c.CallId))
            .Select(WrittenBy)
            .FirstOrDefault(list => list is not null);
    }

    public JsonArray ToJson() =>
        [.. Items.Select(i => new JsonObject { ["content"] = i.Content, ["status"] = WordFor(i.Status) })];

    public static string WordFor(TodoStatus status) => status switch
    {
        TodoStatus.Pending => Pending,
        TodoStatus.InProgress => InProgress,
        TodoStatus.Completed => Completed,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    // However it is cased and joined: in-progress and inProgress are what a model means by in_progress.
    private static TodoStatus? StatusOf(string? word) =>
        word?.Trim().Replace("_", "").Replace("-", "").Replace(" ", "").ToLowerInvariant() switch
        {
            "pending" => TodoStatus.Pending,
            "inprogress" => TodoStatus.InProgress,
            "completed" => TodoStatus.Completed,
            _ => null
        };

    private static TodoList? Parsed(JsonNode? arguments)
    {
        try
        {
            return From((arguments as JsonObject)?[TodoTools.TodosParameter]?.Deserialize<TodoEntry?[]>(AIJsonUtilities.DefaultOptions)).List;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
using Domain.DTOs.WebChat;
using Domain.Tools.Todo;

namespace WebChat.Client.Components.Chat;

// How the to-do list a model keeps of its own work reads on the page (TodoList).
public static class TodoDisplay
{
    // The calls a reply's list is read off: the latest that was answered, whose answer is the list, and the ones
    // still out after it while the reply is at work, so the list moves as the model writes it and not only once the
    // work sent beside it is done. Once the reply ended nobody answers those, and the model goes on from the list
    // before them.
    public static IReadOnlyList<ToolCallStep> Standing(IReadOnlyList<ActivityStep> steps, bool live)
    {
        var calls = steps.Select(s => s.Tool).OfType<ToolCallStep>()
            .Where(call => call.Name == TodoTools.Write && (call.Outcome is ToolCallOutcome.Done || (live && !call.HasAnswered)))
            .ToList();
        return [.. calls.Skip(calls.FindLastIndex(call => call.HasAnswered))];
    }

    // None where the only calls are still out and change a list an earlier reply wrote, until they are answered.
    public static TodoList? ListOf(IReadOnlyList<ToolCallStep> standing) =>
        standing.Aggregate((TodoList?)null, (list, call) =>
            call.HasAnswered ? TodoList.WrittenBy(call) : (list ?? TodoList.Empty).After(call) ?? list);

    public static string Progress(TodoList list) =>
        list.Items.Count == 0 ? "cleared" : $"{list.Finished} of {list.Items.Count} done";

    public static string? Now(TodoList list) =>
        list.Items.FirstOrDefault(i => i.Status == TodoStatus.InProgress)?.Content;

    public static string StatusText(TodoStatus status) => status switch
    {
        TodoStatus.Completed => "Done",
        TodoStatus.InProgress => "In progress",
        _ => "To do"
    };

    public static string StatusClass(TodoStatus status) => status switch
    {
        TodoStatus.Completed => "done",
        TodoStatus.InProgress => "now",
        _ => "left"
    };
}
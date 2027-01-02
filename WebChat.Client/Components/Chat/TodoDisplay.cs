using Domain.DTOs.WebChat;
using Domain.Tools.Todo;

namespace WebChat.Client.Components.Chat;

// How the to-do list a model keeps of its own work reads on the page (TodoList).
public static class TodoDisplay
{
    // The call whose list stands for what a reply did: the latest that wrote one. One still out counts while
    // the reply is at work, so the list moves as the model writes it, and not once it ended, when nobody
    // answered that call and the model goes on from the list before it.
    public static ToolCallStep? Standing(IReadOnlyList<ActivityStep> steps, bool live) =>
        steps.Select(s => s.Tool).LastOrDefault(call =>
            call is { Name: TodoTools.Write } && (call.Outcome is ToolCallOutcome.Done || (live && !call.HasAnswered)));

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
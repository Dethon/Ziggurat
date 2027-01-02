using System.Text.Json;
using Domain.Conversations;
using Domain.DTOs.WebChat;
using Domain.Tools.Todo;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Todo;

public class TodoToolsTests
{
    private static object Item(string content, string status) => new { content, status };

    private static FunctionCallContent Write(string callId, params object[] todos) => new(
        callId, TodoTools.Write,
        new Dictionary<string, object?> { ["todos"] = JsonSerializer.SerializeToElement(todos) });

    private static IReadOnlyList<ChatMessage> Answered(FunctionCallContent call) =>
        [new(ChatRole.Assistant, [call]), new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "{}")])];

    private static async Task<JsonElement> RunAsync(
        string tool, IReadOnlyList<ChatMessage> conversation, object? todos = null)
    {
        var arguments = new AIFunctionArguments
        {
            Context = new Dictionary<object, object?> { [ConversationSoFar.ContextKey] = new ConversationSoFar(conversation) }
        };
        if (todos is not null)
        {
            arguments["todos"] = JsonSerializer.SerializeToElement(todos);
        }

        return JsonSerializer.SerializeToElement(
            await TodoTools.Create().Single(t => t.Name == tool).InvokeAsync(arguments));
    }

    [Fact]
    public async Task AListWritten_IsReadBackAsItWasLastWritten()
    {
        IReadOnlyList<ChatMessage> conversation =
        [
            .. Answered(Write("c1", Item("model the body", "in_progress"), Item("paint it", "pending"))),
            .. Answered(Write("c2", Item("model the body", "completed"), Item("paint it", "in_progress")))
        ];

        var read = await RunAsync(TodoTools.Read, conversation);

        read.GetProperty("todos").EnumerateArray()
            .Select(t => $"{t.GetProperty("status").GetString()}: {t.GetProperty("content").GetString()}")
            .ShouldBe(["completed: model the body", "in_progress: paint it"]);
    }

    [Fact]
    public async Task WithNoListWritten_TheReadSaysSo()
    {
        var read = await RunAsync(TodoTools.Read, [new(ChatRole.User, "hello")]);

        read.GetProperty("todos").GetArrayLength().ShouldBe(0);
        read.GetProperty("message").GetString()!.ShouldContain("no list");
    }

    // A list sent whole forgets as easily as it removes, and the two look the same: the answer names what went
    // unfinished, so a model that forgot it puts it back. What was finished may go without a word.
    [Fact]
    public async Task AnUnfinishedItemLeftOut_IsNamedInTheAnswer()
    {
        var conversation = Answered(
            Write("c1", Item("model the body", "completed"), Item("paint it", "pending"), Item("render the back", "pending")));

        var answer = await RunAsync(TodoTools.Write, conversation, new[] { Item("Paint it", "in_progress") });

        answer.GetProperty("completed").GetInt32().ShouldBe(0);
        answer.GetProperty("unfinished").GetInt32().ShouldBe(1);
        answer.GetProperty("removedUnfinished").EnumerateArray().Select(e => e.GetString()).ShouldBe(["render the back"]);
    }

    [Fact]
    public async Task AListThatKeepsEverything_NamesNothingRemoved()
    {
        var conversation = Answered(Write("c1", Item("paint it", "pending")));

        var answer = await RunAsync(TodoTools.Write, conversation, new[] { Item("paint it", "completed"), Item("show it", "pending") });

        answer.TryGetProperty("removedUnfinished", out _).ShouldBeFalse();
        answer.GetProperty("completed").GetInt32().ShouldBe(1);
    }

    [Theory]
    [InlineData("paint it", "done", "`completed`")]
    [InlineData("  ", "pending", "`content`")]
    public async Task AnItemThatIsNone_IsRefusedWithWhatItShouldBe(string content, string status, string said)
    {
        var answer = await RunAsync(TodoTools.Write, [], new[] { Item(content, status) });

        answer.GetProperty("ok").GetBoolean().ShouldBeFalse();
        answer.GetProperty("errorCode").GetString().ShouldBe("invalid_argument");
        answer.GetProperty("message").GetString()!.ShouldContain(said);
    }

    [Fact]
    public async Task AListPastItsBounds_IsRefused()
    {
        var many = await RunAsync(TodoTools.Write, [], Enumerable.Range(0, TodoList.MaxItems + 1).Select(i => Item($"step {i}", "pending")));
        var wordy = await RunAsync(TodoTools.Write, [], new[] { Item(new string('x', TodoList.MaxContentLength + 1), "pending") });

        many.GetProperty("ok").GetBoolean().ShouldBeFalse();
        wordy.GetProperty("ok").GetBoolean().ShouldBeFalse();
    }

    // The list stands as it was: neither a call that was refused nor one still unanswered wrote one.
    [Fact]
    public void ACallThatWroteNoList_LeavesTheOneBefore()
    {
        IReadOnlyList<ChatMessage> conversation =
        [
            .. Answered(Write("c1", Item("paint it", "pending"))),
            .. Answered(Write("c2", Item("paint it", "nearly there"))),
            new(ChatRole.Assistant, [Write("c3", Item("another thing", "pending"))])
        ];

        TodoList.LatestIn(conversation)!.Items.ShouldBe([new TodoItem("paint it", TodoStatus.Pending)]);
    }

    [Theory]
    [InlineData("in-progress")]
    [InlineData("inProgress")]
    [InlineData("In Progress")]
    public void AStatusSpelledAnotherWay_IsReadAsMeant(string status) =>
        TodoList.From([new TodoEntry("paint it", status)]).List!.Items.Single().Status.ShouldBe(TodoStatus.InProgress);

    [Fact]
    public void ThePageReadsTheSameList_OffTheCallItHolds()
    {
        var step = ToolSteps.Call(Write("c1", Item("paint it", "in_progress")));

        TodoList.WrittenBy(step)!.Items.ShouldBe([new TodoItem("paint it", TodoStatus.InProgress)]);
        TodoList.WrittenBy(step with { Outcome = ToolCallOutcome.Failed }).ShouldBeNull();
        TodoList.WrittenBy(step with { Name = "mcp__x__glob" }).ShouldBeNull();
    }

    // Folded or not, and however long: the longest list there is passes what any other call's arguments are cut to.
    [Fact]
    public void TheLongestList_ReachesThePageWhole()
    {
        var items = Enumerable.Range(0, TodoList.MaxItems).Select(i => Item($"{i:00} {new string('x', TodoList.MaxContentLength - 3)}", "pending"));
        var call = Write("c1", [.. items]);

        TodoList.WrittenBy(ToolSteps.Call(call))!.Items.Count.ShouldBe(TodoList.MaxItems);
        TodoList.WrittenBy(ToolSteps.CallOutline(call))!.Items.Count.ShouldBe(TodoList.MaxItems);
    }

    // The model is told the words there are by the schema, not only by a refusal.
    [Fact]
    public void TheSchema_NamesTheStatuses()
    {
        var schema = TodoTools.Create().Single(t => t.Name == TodoTools.Write).JsonSchema.ToString();

        schema.ShouldContain("in_progress");
        schema.ShouldContain("\"enum\"");
    }
}
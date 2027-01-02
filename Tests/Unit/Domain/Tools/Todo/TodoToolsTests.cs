using System.Text.Json;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.WebChat;
using Domain.Tools.Todo;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Tools.Todo;

public class TodoToolsTests
{
    private static readonly object[] _dragon =
    [
        new { content = "model it", status = "in_progress" }, new { content = "paint it" }, new { content = "show it" }
    ];

    private static FunctionCallContent Write(string callId, params object[] todos) => new(
        callId, TodoTools.Write, new Dictionary<string, object?> { ["todos"] = JsonSerializer.SerializeToElement(todos) });

    private static FunctionCallContent Rewrite(string callId, params object[] todos) => new(
        callId, TodoTools.Write,
        new Dictionary<string, object?> { ["todos"] = JsonSerializer.SerializeToElement(todos), ["replace"] = true });

    private static FunctionCallContent Read(string callId) => new(callId, TodoTools.Read, new Dictionary<string, object?>());

    // The calls of one message, each run as the loop runs it: handed the conversation up to the message they are in,
    // and answered together once all have run.
    private static async Task<IReadOnlyList<ChatMessage>> RoundAsync(
        IReadOnlyList<ChatMessage> before, params FunctionCallContent[] calls)
    {
        IReadOnlyList<ChatMessage> asked = [.. before, new(ChatRole.Assistant, [.. calls])];
        var answers = await Task.WhenAll(calls.Select(async call => (AIContent)new FunctionResultContent(
            call.CallId,
            await TodoTools.Create().Single(t => t.Name == call.Name).InvokeAsync(new AIFunctionArguments(call.Arguments)
            {
                Context = new Dictionary<object, object?> { [ConversationSoFar.ContextKey] = new ConversationSoFar(asked, call.CallId) }
            }))));
        return [.. asked, new(ChatRole.Tool, [.. answers])];
    }

    private static async Task<IReadOnlyList<ChatMessage>> RoundsAsync(params FunctionCallContent[] calls)
    {
        IReadOnlyList<ChatMessage> line = [];
        foreach (var call in calls)
        {
            line = await RoundAsync(line, call);
        }

        return line;
    }

    private static JsonElement AnswerTo(IReadOnlyList<ChatMessage> line, string callId) =>
        JsonSerializer.SerializeToElement(
            line.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == callId).Result);

    private static IReadOnlyList<string> Listed(JsonElement answer) =>
    [
        .. answer.GetProperty("todos").EnumerateArray()
            .Select(t => $"{t.GetProperty("item").GetInt32()} {t.GetProperty("status").GetString()}: {t.GetProperty("content").GetString()}")
    ];

    private static ToolCallStep OnThePage(IReadOnlyList<ChatMessage> line, string callId)
    {
        var contents = line.SelectMany(m => m.Contents).ToList();
        return ToolSteps.Call(contents.OfType<FunctionCallContent>().Single(c => c.CallId == callId))
            .Merge(ToolSteps.Result(contents.OfType<FunctionResultContent>().Single(r => r.CallId == callId)));
    }

    // The answer is the whole list, whatever the call sent of it: the model never has to keep it in mind, nor to copy it.
    [Fact]
    public async Task AnItemNamedByItsNumber_IsChanged_AndTheRestStand()
    {
        var line = await RoundsAsync(
            Write("c1", _dragon),
            Write("c2", new { item = 1, status = "completed" }, new { item = 2, status = "in_progress", content = "paint it red" }));

        Listed(AnswerTo(line, "c1")).ShouldBe(["1 in_progress: model it", "2 pending: paint it", "3 pending: show it"]);
        Listed(AnswerTo(line, "c2")).ShouldBe(["1 completed: model it", "2 in_progress: paint it red", "3 pending: show it"]);
    }

    // A number given to a new list is the model's own counting, and words already on the list are that item, not a second
    // one: a model that sends its list whole each time keeps one list.
    [Fact]
    public async Task AnItemNotOnTheList_IsAdded_AndOneWhoseWordsAreOnIt_IsThatItem()
    {
        var line = await RoundsAsync(
            Write("c1", new { item = 1, content = "model it" }, new { item = 2, content = "paint it" }),
            Write("c2", new { content = "MODEL it", status = "completed" }, new { content = "show it" }));

        Listed(AnswerTo(line, "c2")).ShouldBe(["1 completed: MODEL it", "2 pending: paint it", "3 pending: show it"]);
    }

    // The next change is written from an answer already read, so a number never comes to mean another item.
    [Fact]
    public async Task AnItemRemoved_LeavesTheOthersTheirNumbers()
    {
        var line = await RoundsAsync(
            Write("c1", _dragon), Write("c2", new { item = 2, status = "removed" }), Write("c3", new { item = 3, status = "completed" }));

        Listed(AnswerTo(line, "c3")).ShouldBe(["1 in_progress: model it", "3 completed: show it"]);
    }

    // Asked at once, before either answer is read: the second is made on what the first left.
    [Fact]
    public async Task TwoCallsOfOneMessage_BothCount()
    {
        var line = await RoundAsync(
            await RoundsAsync(Write("c1", _dragon)),
            Write("c2", new { item = 1, status = "completed" }), Write("c3", new { item = 2, status = "in_progress" }), Read("r1"));

        Listed(AnswerTo(line, "c3")).ShouldBe(["1 completed: model it", "2 in_progress: paint it", "3 pending: show it"]);
        Listed(AnswerTo(line, "r1")).ShouldBe(Listed(AnswerTo(line, "c3")));
        TodoList.LatestIn(line)!.Finished.ShouldBe(1);
    }

    // A list sent whole forgets as easily as it removes, and the two look the same: the answer names what went unfinished,
    // so a model that forgot it puts it back. An item it keeps needs its number alone.
    [Fact]
    public async Task AListReplaced_IsWhatWasSent_AndAnUnfinishedItemLeftOutIsNamed()
    {
        var line = await RoundsAsync(
            Write("c1", _dragon),
            Rewrite("c2", new { item = 3 }, new { content = "print it" }, new { item = 1, status = "completed" }),
            Rewrite("c3", new { item = 1 }, new { item = 2 }),
            Rewrite("c4", new { item = 1, content = "print it" }, new { item = 3, content = "sell it" }));

        Listed(AnswerTo(line, "c2")).ShouldBe(["1 pending: show it", "2 pending: print it", "3 completed: model it"]);
        AnswerTo(line, "c2").GetProperty("removedUnfinished").EnumerateArray().Select(e => e.GetString()).ShouldBe(["paint it"]);
        AnswerTo(line, "c3").TryGetProperty("removedUnfinished", out _).ShouldBeFalse();
        Listed(AnswerTo(line, "c4")).ShouldBe(["1 pending: print it", "2 pending: sell it"]);
    }

    [Fact]
    public async Task AListReplacedByNothing_IsCleared()
    {
        var line = await RoundsAsync(Write("c1", _dragon), Rewrite("c2"));

        TodoList.LatestIn(line)!.Items.ShouldBeEmpty();
    }

    public static TheoryData<object[], string> Wrong => new()
    {
        { [new { item = 1, status = "done" }], "`completed`" },
        { [new { item = 1, status = "completed" }, new { item = 7, status = "completed" }], "1, 2, 3" },
        { [new { content = "never listed", status = "removed" }], "never listed" },
        { [new { content = "  " }], "`content`" },
        { [new { content = new string('x', TodoList.MaxContentLength + 1) }], "characters" },
        { [.. Enumerable.Range(0, TodoList.MaxItems).Select(i => new { content = $"step {i}" })], "too many" },
        { [], "`replace`" }
    };

    // Whole: what could be read of the call is not done either, so the model sends the same again, corrected.
    [Theory]
    [MemberData(nameof(Wrong))]
    public async Task ACallThatCannotBeRead_IsRefusedSayingWhy_AndChangesNothing(object[] todos, string said)
    {
        var line = await RoundsAsync(Write("c1", _dragon), Write("c2", todos));

        var answer = AnswerTo(line, "c2");
        answer.GetProperty("ok").GetBoolean().ShouldBeFalse();
        answer.GetProperty("errorCode").GetString().ShouldBe("invalid_argument");
        answer.GetProperty("message").GetString()!.ShouldContain(said);
        TodoList.LatestIn(line)!.ShouldBe(TodoList.LatestIn(line.Take(2)), new SameItems());
    }

    [Fact]
    public async Task ACallNobodyAnswered_LeavesTheListBefore()
    {
        IReadOnlyList<ChatMessage> line =
            [.. await RoundsAsync(Write("c1", _dragon)), new(ChatRole.Assistant, [Write("c2", new { item = 1, status = "completed" })])];

        TodoList.LatestIn(line)!.Finished.ShouldBe(0);
        Listed(AnswerTo(await RoundAsync(line, Read("r1")), "r1"))[0].ShouldBe("1 in_progress: model it");
    }

    [Fact]
    public async Task WithNoListWritten_TheReadSaysSo()
    {
        var read = AnswerTo(await RoundsAsync(Read("r1")), "r1");

        read.GetProperty("todos").GetArrayLength().ShouldBe(0);
        read.GetProperty("message").GetString()!.ShouldContain("no list");
    }

    [Theory]
    [InlineData("in-progress")]
    [InlineData("inProgress")]
    [InlineData("In Progress")]
    public async Task AStatusSpelledAnotherWay_IsReadAsMeant(string status) =>
        TodoList.LatestIn(await RoundsAsync(Write("c1", new { content = "paint it", status })))!
            .Items.Single().Status.ShouldBe(TodoStatus.InProgress);

    [Fact]
    public async Task ThePageReadsTheSameList_OffTheCallItHolds()
    {
        var line = await RoundsAsync(Write("c1", _dragon), Write("c2", new { item = 1, status = "completed" }));
        var step = OnThePage(line, "c2");

        TodoList.WrittenBy(step)!.ShouldBe(TodoList.LatestIn(line), new SameItems());
        TodoList.WrittenBy(step with { Name = "mcp__x__glob" }).ShouldBeNull();
        TodoList.WrittenBy(step with { Result = null, Outcome = null }).ShouldBeNull();
    }

    // A call goes out beside the work it is about, and is answered when that is: until then the page does to the list
    // what the call will.
    [Fact]
    public async Task ACallStillOut_ChangesTheListOnThePage_AsItsAnswerWill()
    {
        var line = await RoundsAsync(Write("c1", _dragon), Write("c2", new { item = 1, status = "completed" }, new { content = "print it" }));
        var before = TodoList.WrittenBy(OnThePage(line, "c1"))!;
        var stillOut = ToolSteps.Call(line.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single(c => c.CallId == "c2"));

        before.After(stillOut)!.ShouldBe(TodoList.LatestIn(line), new SameItems());
        TodoList.Empty.After(stillOut).ShouldBeNull();
    }

    // Folded or not, and however long: the longest list there is passes what any other answer is cut to.
    [Fact]
    public async Task TheLongestList_ReachesThePageWhole()
    {
        var items = Enumerable.Range(0, TodoList.MaxItems).Select(i => new { content = $"{i:00} {new string('x', TodoList.MaxContentLength - 3)}" });
        var line = await RoundsAsync(Write("c1", [.. items]));
        var answer = line.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single();
        var folded = ToolSteps.CallOutline(line.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Single())
            .Merge(ToolSteps.ResultOutline(answer));

        TodoList.WrittenBy(OnThePage(line, "c1"))!.Items.Count.ShouldBe(TodoList.MaxItems);
        TodoList.WrittenBy(folded)!.Items.Count.ShouldBe(TodoList.MaxItems);
    }

    // The model is told the words there are by the schema, not only by a refusal, and that an item needs none of its
    // fields: one it must fill is one it makes up.
    [Fact]
    public void TheSchema_NamesTheStatuses_AndDemandsNoFieldOfAnItem()
    {
        var schema = TodoTools.Create().Single(t => t.Name == TodoTools.Write).JsonSchema;
        var item = schema.GetProperty("properties").GetProperty("todos").GetProperty("items");

        item.GetProperty("properties").GetProperty("status").GetProperty("enum").EnumerateArray().Select(e => e.GetString())
            .ShouldBe(["pending", "in_progress", "completed", "removed"]);
        item.TryGetProperty("required", out _).ShouldBeFalse();
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(["todos"]);
    }

    private sealed class SameItems : IEqualityComparer<TodoList?>
    {
        public bool Equals(TodoList? x, TodoList? y) => x is not null && y is not null && x.Items.SequenceEqual(y.Items);

        public int GetHashCode(TodoList? list) => list?.Items.Count ?? 0;
    }
}
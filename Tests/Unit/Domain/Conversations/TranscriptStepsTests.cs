using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.WebChat;
using Domain.Tools.Ask;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

public class TranscriptStepsTests
{
    private static ChatMessage User(string text) => new(ChatRole.User, text);

    private static ChatMessage Assistant(params AIContent[] contents) => new(ChatRole.Assistant, contents);

    private static ChatMessage Tool(string callId, object? result) =>
        new(ChatRole.Tool, [new FunctionResultContent(callId, result)]);

    private static FunctionCallContent Call(string id, string name = "mcp__x__glob") =>
        new(id, name, new Dictionary<string, object?> { ["pattern"] = "*" });

    private static IReadOnlyList<string> Describe(IReadOnlyList<TurnStep>? steps) =>
        steps?.Select(s => s.Reasoning is { } r ? $"think:{r}" : $"{s.Tool!.CallId}:{s.Tool.Outcome}").ToList() ?? [];

    [Fact]
    public void ToolsThenAnAnswer_AreTheAnswersStepsBeforeItsWords()
    {
        var answer = Assistant(new TextContent("done"));
        List<ChatMessage> line =
        [
            User("go"),
            Assistant(new TextReasoningContent("look "), new TextReasoningContent("first"), Call("c1")),
            Tool("c1", "a.txt"),
            answer
        ];

        var steps = TranscriptSteps.Of(line);

        Describe(steps[answer].Before).ShouldBe(["think:look first", "c1:Done"]);
        steps[answer].After.ShouldBeNull();
        steps[answer].Before![1].Tool!.Result.ShouldBe("a.txt");
    }

    [Fact]
    public void ARepliesOwnReasoning_IsBeforeItsWords()
    {
        var answer = Assistant(new TextReasoningContent("hmm"), new TextContent("hi"));

        Describe(TranscriptSteps.Of([User("hey"), answer])[answer].Before).ShouldBe(["think:hmm"]);
    }

    [Fact]
    public void WordsThatLedToACall_PassTheCallToTheNextWords()
    {
        var interim = Assistant(new TextContent("let me look"), Call("c1"));
        var answer = Assistant(new TextContent("found it"));

        var steps = TranscriptSteps.Of([User("go"), interim, Tool("c1", "x"), answer]);

        steps.ContainsKey(interim).ShouldBeFalse();
        Describe(steps[answer].Before).ShouldBe(["c1:Done"]);
    }

    [Fact]
    public void CallsAfterTheTurnsLastWords_AreThoseWordsStepsAfter()
    {
        var interim = Assistant(new TextContent("on it"), Call("c1"));
        List<ChatMessage> line =
        [
            User("go"), interim, Tool("c1", "x"), Assistant(Call("c2")), Tool("c2", "y"), User("actually stop")
        ];

        Describe(TranscriptSteps.Of(line)[interim].After).ShouldBe(["c1:Done", "c2:Done"]);
    }

    [Fact]
    public void AReplyCutBeforeItSaidAWord_HangsItsCallsOnTheResultThatStandsForIt()
    {
        var standIn = Tool("c2", "y");
        List<ChatMessage> line =
        [
            User("go"), Assistant(Call("c1")), Tool("c1", "x"), Assistant(Call("c2")), standIn, User("steer")
        ];

        Describe(TranscriptSteps.Of(line)[standIn].Before).ShouldBe(["c1:Done", "c2:Done"]);
    }

    [Fact]
    public void ACallTurnedDown_IsDeclined_OnTheLineSaidInItsPlace()
    {
        var turnedDown = Tool("c1", ApprovalRejection.ResultFor("mcp__x__delete"));

        var steps = TranscriptSteps.Of([User("delete it"), Assistant(Call("c1", "mcp__x__delete")), turnedDown]);

        Describe(steps[turnedDown].Before).ShouldBe(["c1:Declined"]);
    }

    [Fact]
    public void EachTurnKeepsItsOwnSteps()
    {
        var first = Assistant(new TextContent("one"));
        var second = Assistant(new TextContent("two"));

        var steps = TranscriptSteps.Of(
            [User("a"), Assistant(Call("c1")), Tool("c1", "x"), first, User("b"), Assistant(Call("c2")), Tool("c2", "y"), second]);

        Describe(steps[first].Before).ShouldBe(["c1:Done"]);
        Describe(steps[second].Before).ShouldBe(["c2:Done"]);
    }

    [Fact]
    public void ACallWithNoAnswer_IsStillShown_NotAnswered()
    {
        var answer = Assistant(new TextContent("stopped"));

        var steps = TranscriptSteps.Of([User("go"), Assistant(Call("c1")), answer]);

        steps[answer].Before!.Single().Tool!.HasAnswered.ShouldBeFalse();
    }

    // A call whose answer showed the model a picture names the copy the chat keeps of it.
    [Fact]
    public void ACallThatShowedAPicture_NamesItsCopy()
    {
        var answer = Assistant(new TextContent("a cat"));
        var envelope = System.Text.Json.JsonSerializer.SerializeToElement(new global::Domain.DTOs.FileSystem.FsImageReadResult
        {
            FilePath = "/vault/cat.png", MediaType = "image/png", Shown = true
        }, global::Domain.DTOs.FileSystem.FsResultContract.SerializerOptions);

        var steps = TranscriptSteps.Of([User("show me"), Assistant(Call("c1", "file_read")), Tool("c1", envelope), answer], "42:7");

        steps[answer].Before!.Single().Tool!.Images.ShouldHaveSingleItem().Id.ShouldBe("42-7/tool-c1");
        TranscriptSteps.Of([User("show me"), Assistant(Call("c1", "file_read")), Tool("c1", envelope), answer])[answer]
            .Before!.Single().Tool!.Images.ShouldBeNull();
    }

    // An error a turn went on past is said on the call it came after, as it was while the turn streamed:
    // beside that call's result, or first in the answer that came in the failed one's place.
    [Fact]
    public void AnErrorTheTurnWentOnPast_IsOnTheCallItCameAfter()
    {
        var answer = Assistant(new ErrorContent("still overloaded"), new TextContent("done"));
        List<ChatMessage> line =
        [
            User("go"),
            Assistant(Call("c1"), Call("c2")),
            new(ChatRole.Tool, [new FunctionResultContent("c2", "b"), new FunctionResultContent("c1", "a"), new ErrorContent("overloaded")]),
            Assistant(Call("c3")),
            Tool("c3", "c"),
            answer
        ];

        TranscriptSteps.Of(line)[answer].Before!.Select(s => (s.Tool!.CallId, string.Join(",", s.Tool.ErrorsAfter ?? [])))
            .ShouldBe([("c1", ""), ("c2", "overloaded"), ("c3", "still overloaded")]);
    }

    // An error is never put on a call of the turn before its own.
    [Fact]
    public void AnErrorOfATurnThatMadeNoCall_IsOnNoCall()
    {
        var first = Assistant(new TextContent("one"));

        TranscriptSteps.Of([User("a"), Assistant(Call("c1")), Tool("c1", "x"), first, User("b"), Assistant(new ErrorContent("overloaded"))])[first]
            .Before!.Single().Tool!.ErrorsAfter.ShouldBeNull();
    }

    // Where the conversation was summarised while a turn was at work is said on the call the summary's
    // round is shown to end on, as it was while the turn streamed.
    [Fact]
    public void ACallTheConversationWasSummarisedAfter_SaysSo()
    {
        var answer = Assistant(new TextContent("done"));
        List<ChatMessage> line =
        [
            User("go"), Assistant(Call("c1")), Tool("c1", "a.txt"), Assistant(Call("c2")), Tool("c2", "b.txt"), answer
        ];

        var steps = TranscriptSteps.Of(
            line, compacted: new Dictionary<string, CompactionMark> { ["c1"] = new(900, 120), ["gone"] = new(500, 90) });

        steps[answer].Before!.Select(s => s.Tool!.Compacted).ShouldBe([new CompactionMark(900, 120), null]);
        steps[answer].Before![0].Tool!.Outcome.ShouldBe(ToolCallOutcome.Done);
    }

    private static readonly FunctionCallContent _question = new(
        "q1", AskPersonTool.Callable, new Dictionary<string, object?> { ["question"] = "Which jam?" });

    // Everything a step says beside its detail: reasoning, a call that failed, one that showed the person
    // a file, the model's question, an error gone past and a summary.
    private static List<ChatMessage> LineOfEveryKind(ChatMessage interim, ChatMessage answer) =>
    [
        User("go"),
        Assistant(new TextReasoningContent("look first"), Call("c1")),
        new(ChatRole.Tool, [new FunctionResultContent("c1", """{"ok":false,"message":"no such file"}"""), new ErrorContent("overloaded")]),
        interim,
        Tool("c2", System.Text.Json.JsonSerializer.SerializeToElement(new global::Domain.DTOs.FileSystem.FsImageReadResult
        {
            FilePath = "/vault/cat.png", MediaType = "image/png", Shown = true
        }, global::Domain.DTOs.FileSystem.FsResultContract.SerializerOptions)),
        Assistant(_question),
        Tool("q1", "plum"),
        answer
    ];

    // What a page draws of a folded group is all in the outline, step for step where the detail has it, so
    // reading the detail changes nothing but what an opened group shows.
    [Fact]
    public void AnOutline_HasEveryStepInItsPlace_SayingAllButItsDetail()
    {
        var interim = Assistant(new TextContent("let me see"), Call("c2", "file_read"));
        var answer = Assistant(new TextContent("done"));
        var line = LineOfEveryKind(interim, answer);
        var compacted = new Dictionary<string, CompactionMark> { ["c2"] = new(900, 120) };

        var whole = TranscriptSteps.Of(line, "42:7", compacted: compacted);
        var outline = TranscriptSteps.Of(line, "42:7", compacted: compacted, outlined: true);

        outline.Keys.ShouldBe(whole.Keys);
        outline[interim].Before.ShouldBe(whole[interim].Before!.Select(Outlined), new StepComparer());
        outline[answer].Before.ShouldBe(whole[answer].Before!.Select(Outlined), new StepComparer());
        outline[answer].Before![^1].Tool!.Arguments!.ShouldContain("Which jam?");
        whole[answer].Before![0].Tool!.Images.ShouldNotBeNull();
        whole[interim].Before![1].Tool!.Outcome.ShouldBe(ToolCallOutcome.Failed);
        whole[interim].Before![1].Tool!.ErrorsAfter.ShouldBe(["overloaded"]);
    }

    private static TurnStep Outlined(TurnStep step) => step.Tool is { } tool
        ? new TurnStep(Tool: tool with { Arguments = tool.CallId == "q1" ? tool.Arguments : null, Result = null })
        : new TurnStep(Reasoning: "");

    private sealed class StepComparer : IEqualityComparer<TurnStep>
    {
        public bool Equals(TurnStep? x, TurnStep? y) => Json(x) == Json(y);

        public int GetHashCode(TurnStep step) => Json(step).GetHashCode();

        private static string Json(TurnStep? step) => System.Text.Json.JsonSerializer.Serialize(step);
    }

    [Fact]
    public void StepsAskedOfOneMessage_AreItsAlone()
    {
        var interim = Assistant(new TextContent("let me see"), Call("c2", "file_read"));
        var answer = Assistant(new TextContent("done"));
        var line = LineOfEveryKind(interim, answer);

        var steps = TranscriptSteps.Of(line, only: message => ReferenceEquals(message, answer));

        steps.Keys.ShouldBe([answer]);
        Describe(steps[answer].Before).ShouldBe(["c2:Done", "q1:Done"]);
    }

    // A long conversation has thousands of steps, most of whose fields say nothing.
    [Fact]
    public void AStep_IsSentWithoutTheFieldsItLeavesUnsaid()
    {
        System.Text.Json.JsonSerializer.Serialize(
                new TurnStep(Tool: new ToolCallStep { CallId = "c1", Name = "look", Outcome = ToolCallOutcome.Done }),
                System.Text.Json.JsonSerializerOptions.Web)
            .ShouldBe("""{"tool":{"callId":"c1","name":"look","outcome":0}}""");
    }
}
using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Components.Chat;
using WebChat.Client.Models;

namespace Tests.Unit.WebChat.Client.Components;

public sealed class TurnLayoutTests
{
    private static ChatMessageModel User(string text) => new() { Role = "user", Content = text };

    private static ChatMessageModel Says(string text, string? id = null) =>
        new() { Role = "assistant", Content = text, MessageId = id };

    private static ToolCallStep Call(string id, string name = "mcp__x__glob") =>
        new() { CallId = id, Name = name, Arguments = """{"pattern":"*"}""" };

    private static ToolCallStep Answer(string id, ToolCallOutcome outcome = ToolCallOutcome.Done) =>
        new() { CallId = id, Result = "a.txt", Outcome = outcome };

    private static ChatMessageModel Calls(params ToolCallStep[] tools) => new() { Role = "assistant", Tools = tools };

    private static IReadOnlyList<string> Describe(ChatMessageModel row) =>
        row.Activity?.Select(s => s.Kind switch
        {
            ActivityKind.Reasoning => $"think:{s.Text}",
            ActivityKind.Words => $"said:{s.Text}",
            _ => $"{s.Tool!.CallId}:{s.Tool.Outcome?.ToString() ?? "running"}"
        }).ToList() ?? [];

    // A model writes its question out and then asks it by the call, in the same words: the call and its
    // card say it, so words that only repeat it are not drawn. Words that say more are kept.
    [Theory]
    [InlineData("Which jam?", new[] { "q1:running" })]
    [InlineData(" which jam?\n", new[] { "q1:running" })]
    [InlineData("Let me check the pantry. Which jam?", new[] { "said:Let me check the pantry. Which jam?", "q1:running" })]
    public void WordsThatOnlyRepeatTheQuestionAskedNext_AreNotDrawn(string written, string[] expected)
    {
        var ask = new ToolCallStep { CallId = "q1", Name = "domain__person__ask", Arguments = """{"question":"Which jam?","choices":["Plum"]}""" };

        var sameMessage = TurnLayout.Rows([User("jam"), Says(written, "m1") with { Tools = [ask] }], replyInProgress: true);
        var apart = TurnLayout.Rows([User("jam"), Says(written, "m1"), Calls(ask)], replyInProgress: true);

        Describe(sameMessage[^1]).ShouldBe(expected);
        Describe(apart[^1]).ShouldBe(expected);
    }

    [Fact]
    public void WordsBeforeAnotherToolsCall_AreKept_EvenWhenAnArgumentRepeatsThem()
    {
        var search = new ToolCallStep { CallId = "c1", Name = "mcp__x__search", Arguments = """{"question":"Which jam?"}""" };

        var rows = TurnLayout.Rows([User("jam"), Says("Which jam?", "m1"), Calls(search)], replyInProgress: true);

        Describe(rows[^1]).ShouldBe(["said:Which jam?", "c1:running"]);
    }

    [Fact]
    public void AReplyThatDidNothingElse_IsItsAnswerAlone()
    {
        var rows = TurnLayout.Rows([User("hi"), Says("hello", "m1")]);

        rows.Count.ShouldBe(2);
        rows[1].Content.ShouldBe("hello");
        rows[1].Activity.ShouldBeEmpty();
    }

    // What a page holds of a reply that ended while it was taking it up again: the call it drew, unanswered,
    // and under it the reply as the conversation kept it, the call answered among its steps
    // (EntryIdNaming.WithMissedTurns). One group, the call drawn once and answered, above the answer.
    [Fact]
    public void ACallDrawnUnanswered_AndTheKeptReplyHoldingItsAnswer_AreOneCallAnswered()
    {
        var kept = Says("Done", "m2") with
        {
            EntryId = "e2",
            Steps = [new TurnStep(Tool: Call("c1").Merge(Answer("c1")))]
        };

        var rows = TurnLayout.Rows([User("go"), Calls(Call("c1")) with { MessageId = "m1" }, kept]);

        rows.Count.ShouldBe(2);
        rows[1].Content.ShouldBe("Done");
        Describe(rows[1]).ShouldBe(["c1:Done"]);
    }

    // Nothing says a reply's words are its answer until it ends: a call may still follow them. Drawn as
    // the answer meanwhile, interim words were a bubble that went away when their call came.
    [Fact]
    public void WhileAReplyIsWritten_ItsLatestWordsAreActivity_AndItsAnswerOnceItEnds()
    {
        ChatMessageModel[] writing = [User("go"), Says("Let me look", "m1")];

        var live = TurnLayout.Rows(writing, replyInProgress: true);
        live[1].Content.ShouldBe("");
        Describe(live[1]).ShouldBe(["said:Let me look"]);

        var called = TurnLayout.Rows([User("go"), Says("Let me look", "m1") with { Tools = [Call("c1")] }], replyInProgress: true);
        called[1].Content.ShouldBe("");
        Describe(called[1]).ShouldBe(["said:Let me look", "c1:running"]);
        called[1].RunKey.ShouldBe(live[1].RunKey);

        var ended = TurnLayout.Rows(writing);
        ended[1].Content.ShouldBe("Let me look");
        Describe(ended[1]).ShouldBeEmpty();
    }

    [Fact]
    public void WhileAReplyIsWritten_EarlierRepliesKeepTheirAnswers()
    {
        var rows = TurnLayout.Rows([User("hi"), Says("hello", "m1"), User("more"), Says("sure", "m2")], replyInProgress: true);

        (rows[1].Content, rows[3].Content).ShouldBe(("hello", ""));
        Describe(rows[3]).ShouldBe(["said:sure"]);
    }

    // A stream is under way before its first message is drawn (another device's question comes as a
    // chunk; a Continue has none), so the last reply may be one stored turns ago: its answer stays where it
    // is, and so does an answer a Continue is adding to.
    [Fact]
    public void WhileAReplyIsWritten_AStoredAnswerStaysAnAnswer_AlsoWhileItIsContinued()
    {
        var kept = Says("hello", "m1") with { EntryId = "e1" };

        TurnLayout.Rows([User("hi"), kept], replyInProgress: true)[1].Content.ShouldBe("hello");

        var continued = TurnLayout.Rows(
            [User("hi"), kept, Says(" there", "m2") with { ContinuesPrevious = true }], replyInProgress: true);
        continued[1].Content.ShouldBe("hello there");
        continued[1].Activity.ShouldBeEmpty();
    }

    [Fact]
    public void ToolsThenAnAnswer_AreOneGroupAboveTheAnswer_EachCallFoldedWithItsAnswer()
    {
        var rows = TurnLayout.Rows(
        [
            User("go"),
            new ChatMessageModel { Role = "assistant", Reasoning = "look first", Tools = [Call("c1")], MessageId = "m1" },
            Calls(Answer("c1")),
            Says("found a.txt", "m2") with { EntryId = "e2" }
        ]);

        rows.Count.ShouldBe(2);
        Describe(rows[1]).ShouldBe(["think:look first", "c1:Done"]);
        rows[1].Activity![1].Tool!.Name.ShouldBe("mcp__x__glob");
        (rows[1].Content, rows[1].EntryId, rows[1].RunKey).ShouldBe(("found a.txt", "e2", "m1"));
    }

    // What streamed and what a reload reads are laid out the same.
    [Fact]
    public void AReplyReadFromTheHistory_IsLaidOutAsItStreamed()
    {
        var streamed = TurnLayout.Rows(
        [
            User("go"),
            new ChatMessageModel { Role = "assistant", Reasoning = "look first", Tools = [Call("c1")] },
            Calls(Answer("c1")),
            Says("found a.txt")
        ]);
        var reloaded = TurnLayout.Rows(
        [
            User("go"),
            Says("found a.txt") with { Steps = [new TurnStep(Reasoning: "look first"), new TurnStep(Tool: Call("c1").Merge(Answer("c1")))] }
        ]);

        reloaded[1].Activity.ShouldBe(streamed[1].Activity);
        reloaded[1].Content.ShouldBe(streamed[1].Content);
    }

    [Fact]
    public void WordsACallCameAfter_AreInterim_InTheGroup()
    {
        var rows = TurnLayout.Rows(
        [
            User("go"), Says("let me look") with { Tools = [Call("c1")] }, Calls(Answer("c1")), Says("done")
        ]);

        Describe(rows[1]).ShouldBe(["said:let me look", "c1:Done"]);
        rows[1].Content.ShouldBe("done");
    }

    // The steer splits the reply's activity in two: the cut reply is a group with no answer, the steer
    // is drawn between, and the reply to it is a group of its own.
    [Fact]
    public void ASteer_SplitsTheReplyInTwo()
    {
        var rows = TurnLayout.Rows(
        [
            User("go"),
            Says("on it", "m1") with { Tools = [Call("c1")] },
            Calls(Answer("c1")),
            User("actually, the other folder"),
            Calls(Call("c2")) with { MessageId = "m3" },
            Calls(Answer("c2")),
            Says("the other folder has b.txt")
        ]);

        rows.Select(r => r.Role).ShouldBe(["user", "assistant", "user", "assistant"]);
        Describe(rows[1]).ShouldBe(["said:on it", "c1:Done"]);
        rows[1].Content.ShouldBeEmpty();
        Describe(rows[3]).ShouldBe(["c2:Done"]);
        rows[3].Content.ShouldBe("the other folder has b.txt");
        rows[1].RunKey.ShouldNotBe(rows[3].RunKey);
    }

    [Fact]
    public void AReplyStillCalling_HasNoAnswerYet()
    {
        var rows = TurnLayout.Rows([User("go"), Says("checking"), Calls(Call("c1"))]);

        Describe(rows[1]).ShouldBe(["said:checking", "c1:running"]);
        rows[1].Content.ShouldBeEmpty();
    }

    [Fact]
    public void AFailure_IsARowOfItsOwn_AfterWhatTheReplyDid()
    {
        var error = new ChatMessageModel { Role = "assistant", Content = "boom", IsError = true };

        var rows = TurnLayout.Rows([User("go"), Calls(Call("c1")), Calls(Answer("c1")), error]);

        rows.Count.ShouldBe(3);
        Describe(rows[1]).ShouldBe(["c1:Done"]);
        rows[2].ShouldBe(error);
    }

    [Fact]
    public void ACallTurnedDown_IsDeclined_AboveTheLineSaidInItsPlace()
    {
        var rows = TurnLayout.Rows(
        [
            User("delete it"),
            Says("x was not run: it was turned down.") with
            {
                Steps = [new TurnStep(Tool: Call("c1").Merge(Answer("c1", ToolCallOutcome.Declined)))]
            }
        ]);

        Describe(rows[1]).ShouldBe(["c1:Declined"]);
        rows[1].Content.ShouldBe("x was not run: it was turned down.");
    }

    // What followed a Continue is the rest of the reply before it: one answer, named as the reply it
    // continues, cut off only if the rest was, with whatever ran between the two in its group.
    [Fact]
    public void AContinuation_IsTheRestOfTheAnswerItContinues()
    {
        var rows = TurnLayout.Rows(
        [
            User("a story"),
            Says("Once upon ", "m1") with { EntryId = "a1", IsInterrupted = true },
            Calls(Call("c1")),
            Calls(Answer("c1")),
            Says("a time.", "m2") with { EntryId = "a2", ContinuesPrevious = true, IsInterrupted = true }
        ]);

        rows.Count.ShouldBe(2);
        (rows[1].Content, rows[1].EntryId, rows[1].IsInterrupted).ShouldBe(("Once upon a time.", "a1", true));
        Describe(rows[1]).ShouldBe(["c1:Done"]);
    }

    // Stopped while it worked, after it had spoken: the reply has no answer, and the mark is on the
    // words it said before its calls, wherever the row is anchored.
    [Fact]
    public void AReplyCutOffAfterItsWordsAndCalls_IsACutOffRow()
    {
        var rows = TurnLayout.Rows(
        [
            User("look it up"),
            Says("Let me look.", "m1") with { EntryId = "a1", IsInterrupted = true, Tools = [Call("c1")] },
            Calls(Answer("c1")),
            Calls(Call("c2")) with { MessageId = "m2", EntryId = "a2" },
            Calls(Answer("c2"))
        ]);

        rows.Count.ShouldBe(2);
        (rows[1].Content, rows[1].IsInterrupted).ShouldBe(("", true));
        MessageActionsLogic.EndsCutOff(rows).ShouldBeTrue();
    }

    [Fact]
    public void AReplysVersions_AreOnItsRow_FromItsFirstMessage()
    {
        var versions = new MessageVersions("u1", 1, 2);

        var rows = TurnLayout.Rows(
        [
            new ChatMessageModel { Role = "assistant", Reasoning = "Thinking", Versions = versions }, Says("Answer")
        ]);

        rows.ShouldHaveSingleItem().Versions.ShouldBe(versions);
        Describe(rows[0]).ShouldBe(["think:Thinking"]);
    }

    // Words right after words, with nothing run between them, are two replies: a fire answered while the
    // person's turn ran, a refusal.
    [Fact]
    public void WordsAfterWords_WithNoCallBetween_AreTwoReplies()
    {
        var rows = TurnLayout.Rows(
        [
            new ChatMessageModel { Role = "assistant", Reasoning = "Thinking" }, Says("First answer", "g1"), Says("Second answer", "g2")
        ]);

        rows.Select(r => r.Content).ShouldBe(["First answer", "Second answer"]);
        Describe(rows[0]).ShouldBe(["think:Thinking"]);
    }

    [Fact]
    public void ANoReplyLine_AndAServiceNotice_PassThrough()
    {
        var noReply = new ChatMessageModel { Role = "assistant", NoReply = true, Versions = new MessageVersions("s", 0, 2) };
        var notice = new ChatMessageModel { Role = "user", Content = "fire", SenderId = "scheduler" };

        var rows = TurnLayout.Rows([notice, Says("done"), User("again"), noReply]);

        rows[0].ShouldBe(notice);
        rows[3].ShouldBe(noReply);
    }

    [Fact]
    public void ACallsAnswerSeenTwice_IsFoldedOnce()
    {
        var rows = TurnLayout.Rows([User("go"), Calls(Call("c1")), Calls(Answer("c1")), Calls(Answer("c1")), Says("ok")]);

        Describe(rows[1]).ShouldBe(["c1:Done"]);
    }

    // A turn's answers all come under one id, kept where the first of them was drawn: an answer is drawn
    // where its call was made, never ahead of it, so words a call followed stay words a call followed and
    // the reply stays one.
    [Fact]
    public void AnswersDrawnBeforeTheirCalls_AreDrawnWhereTheCallsWereMade()
    {
        var rows = TurnLayout.Rows(
        [
            User("improve the bosses"),
            Calls(Call("c1")) with { MessageId = "gen-1" },
            new ChatMessageModel { Role = "assistant", MessageId = "tools", Tools = [Answer("c1"), Answer("c2"), Answer("c3")] },
            Says("The renders are readable", "msg-1") with { Tools = [Call("c2")] },
            Calls(Call("c3")) with { MessageId = "gen-2" },
            Says("Now the boss bar", "msg-2") with { Tools = [Call("c4")] }
        ]);

        rows.Count.ShouldBe(2);
        Describe(rows[1]).ShouldBe(["c1:Done", "said:The renders are readable", "c2:Done", "c3:Done", "said:Now the boss bar", "c4:running"]);
        rows[1].Activity!.Where(s => s.Tool is not null).ShouldAllBe(s => s.Tool!.Name != null);
    }

    // An answer whose call this page never drew still shows, before the reply's answer.
    [Fact]
    public void AnAnswerWhoseCallNeverCame_IsDrawnBeforeTheAnswer()
    {
        var rows = TurnLayout.Rows([User("go"), Calls(Answer("c9")), Says("done")]);

        Describe(rows[1]).ShouldBe(["c9:Done"]);
        rows[1].Content.ShouldBe("done");
    }
}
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

    private static ToolCallStep Failing(string id) => new() { CallId = id, ErrorsAfter = ["overloaded"] };

    private static ChatMessageModel Calls(params ToolCallStep[] tools) => new() { Role = "assistant", Tools = tools };

    private static IReadOnlyList<string> Describe(ChatMessageModel row) =>
        row.Activity?.Select(s => s.Kind switch
        {
            ActivityKind.Reasoning => $"think:{s.Text}",
            ActivityKind.Words => $"said:{s.Text}",
            ActivityKind.Error => $"error:{s.Text}",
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
    // (PageConversation.WithMissedTurns). One group, the call drawn once and answered, above the answer.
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

    // The places a reply branched at a step of its own are its row's, whichever of its messages each was told on.
    [Fact]
    public void TheVersionsWithinAReply_AreAllOnItsRow()
    {
        MessageVersions first = new("t1", 1, 2), second = new("t2", 0, 3);

        var rows = TurnLayout.Rows(
        [
            Calls(Call("c1"), Answer("c1")) with { VersionsWithin = [first] },
            Says("Answer") with { VersionsWithin = [second] }
        ]);

        rows.ShouldHaveSingleItem().VersionsWithin.ShouldBe([first, second]);
        TurnLayout.Rows([Says("Answer")]).ShouldHaveSingleItem().VersionsWithin.ShouldBeNull();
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

    private static ToolCallStep Marked(string id, CompactionMark mark) => new() { CallId = id, Compacted = mark };

    private static IReadOnlyList<string> Describe(IReadOnlyList<ActivitySegment> segments) =>
    [
        .. segments.Select(s =>
            $"{s.Key}[{string.Join(",", s.Steps.Select(a => a.Tool?.CallId ?? a.Kind.ToString()))}]"
            + (s.Live ? "live" : "") + (s.Answered ? "" : "?")
            + (s.EndedBy is { } mark ? $"→{mark.TokensBefore}:{mark.TokensAfter?.ToString() ?? "…"}" : ""))
    ];

    // A conversation summarised while its reply was at work splits what the reply did in two where the
    // summary was written: a group for the work before it, closed, and the work since in a group of its own.
    [Fact]
    public void AReplyItsConversationWasSummarisedUnder_IsSplitAfterTheCallItWasSummarisedAfter()
    {
        var rows = TurnLayout.Rows(
        [
            User("go"),
            Calls(Call("c1")) with { MessageId = "gen-1" },
            Calls(Answer("c1"), Marked("c1", new CompactionMark(900, 120))) with { MessageId = "tools" },
            Calls(Call("c2")) with { MessageId = "gen-2" },
            Calls(Answer("c2"), Marked("c2", new CompactionMark(800, 110))) with { MessageId = "tools" },
            Calls(Call("c3")) with { MessageId = "gen-3" },
            Says("Done", "gen-4")
        ]);

        var reply = rows.Where(r => r.Role == "assistant").ShouldHaveSingleItem();
        reply.Content.ShouldBe("Done");
        Describe(TurnLayout.Segments(reply.Activity!, "gen-1", live: false, answered: true)).ShouldBe(
            ["gen-1[c1]→900:120", "gen-1/after/c1[c2]→800:110", "gen-1/after/c2[c3]"]);
    }

    // The summary is being written, and nothing has been done since: the group before it is closed
    // already, and the line that says so is the reply's sign of progress, with no group under it yet.
    [Fact]
    public void ASummaryBeingWritten_SplitsALiveReply_WithNoGroupAfterItYet()
    {
        var rows = TurnLayout.Rows(
            [User("go"), Calls(Call("c1")), Calls(Answer("c1"), Marked("c1", new CompactionMark(900)))], replyInProgress: true);

        Describe(TurnLayout.Segments(rows[^1].Activity!, "k", live: true)).ShouldBe(["k[c1]→900:…"]);
    }

    // Written, with the reply carrying on from it: there is a group for what comes next before
    // anything is done in it, as a reply has one before its first word.
    [Fact]
    public void AReplyAtWorkPastAWrittenSummary_HasAGroupThere_BeforeItDoesAnythingInIt()
    {
        var rows = TurnLayout.Rows(
            [User("go"), Calls(Call("c1")), Calls(Answer("c1"), Marked("c1", new CompactionMark(900, 120)))], replyInProgress: true);

        Describe(TurnLayout.Segments(rows[^1].Activity!, "k", live: true)).ShouldBe(["k[c1]→900:120", "k/after/c1[]live?"]);
    }

    // Stopped with nothing done since the summary: the reply was cut off in the group before it,
    // which is the one that says so.
    [Fact]
    public void AReplyThatEndedRightAfterItsSummary_WasCutOffInTheGroupBeforeIt()
    {
        var rows = TurnLayout.Rows(
            [User("go"), Calls(Call("c1")), Calls(Answer("c1"), Marked("c1", new CompactionMark(900, 120)))]);

        Describe(TurnLayout.Segments(rows[^1].Activity!, "k", live: false, answered: false)).ShouldBe(["k[c1]?→900:120"]);
    }

    // A summary that did not come, and one a stop cut off before it was written, split nothing.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ASummaryThatWasNotWritten_SplitsNothing(bool withdrawn, bool live)
    {
        var rows = TurnLayout.Rows(
        [
            User("go"), Calls(Call("c1")),
            Calls(Answer("c1"), Marked("c1", new CompactionMark(900)), Marked("c1", new CompactionMark(900, Withdrawn: withdrawn))),
            Calls(Call("c2"))
        ], replyInProgress: live);

        Describe(TurnLayout.Segments(rows[^1].Activity!, "k", live, answered: !live)).ShouldBe([live ? "k[c1,c2]live?" : "k[c1,c2]"]);
    }

    // What streamed and what the history hands back of the same turn are drawn the same: the mark is on
    // the same call either way (TranscriptSteps), so the split a page drew is still there once it reloads.
    [Fact]
    public void TheSameTurn_StreamedAndReadBack_IsSplitTheSame()
    {
        var mark = new CompactionMark(900, 120);
        var streamed = TurnLayout.Rows(
        [
            User("go"),
            Calls(Call("c1"), Call("c2")) with { MessageId = "gen-1", Reasoning = "plan" },
            Calls(Answer("c1"), Answer("c2"), Marked("c2", mark)) with { MessageId = "tools" },
            Calls(Call("c3")) with { MessageId = "gen-2" },
            Calls(Answer("c3")) with { MessageId = "tools" },
            Says("Done", "gen-3")
        ]);
        var readBack = TurnLayout.Rows(
        [
            User("go"),
            Says("Done", "gen-1") with
            {
                EntryId = "e2",
                Steps =
                [
                    new TurnStep(Reasoning: "plan"),
                    new TurnStep(Tool: Call("c1").Merge(Answer("c1"))),
                    new TurnStep(Tool: Call("c2").Merge(Answer("c2")) with { Compacted = mark }),
                    new TurnStep(Tool: Call("c3").Merge(Answer("c3")))
                ]
            }
        ]);

        var live = Describe(TurnLayout.Segments(streamed[^1].Activity!, TurnLayout.KeyOf(streamed[^1], 1), live: false, answered: true));
        live.ShouldBe(["gen-1[Reasoning,c1,c2]→900:120", "gen-1/after/c2[c3]"]);
        Describe(TurnLayout.Segments(readBack[^1].Activity!, TurnLayout.KeyOf(readBack[^1], 1), live: false, answered: true)).ShouldBe(live);
    }

    // An error the reply went on past is a step of its one group, after the call it came after, and stays
    // there once the conversation is read back.
    [Fact]
    public void AnErrorTheReplyWentOnPast_IsAStepOfItsGroup_StreamedAndReadBack()
    {
        var streamed = TurnLayout.Rows(
        [
            User("go"),
            Calls(Call("c1"), Call("c2")) with { MessageId = "gen-1" },
            Calls(Answer("c2"), Answer("c1")) with { MessageId = "tools" },
            Calls(Failing("c2")) with { MessageId = "gen-2" },
            Calls(Call("c3")) with { MessageId = "gen-3" },
            Says("Done", "gen-4")
        ]);
        var readBack = TurnLayout.Rows(
        [
            User("go"),
            Says("Done", "gen-4") with
            {
                EntryId = "e2",
                Steps =
                [
                    new TurnStep(Tool: Call("c1").Merge(Answer("c1"))),
                    new TurnStep(Tool: Call("c2").Merge(Answer("c2")).Merge(Failing("c2"))),
                    new TurnStep(Tool: Call("c3"))
                ]
            }
        ]);

        streamed.Count.ShouldBe(2);
        Describe(streamed[^1]).ShouldBe(["c1:Done", "c2:Done", "error:overloaded", "c3:running"]);
        Describe(readBack[^1]).ShouldBe(Describe(streamed[^1]));
    }

    // Asked again after a summary, the error is of the work since.
    [Fact]
    public void AnErrorAfterASummary_IsInTheGroupAfterIt()
    {
        var rows = TurnLayout.Rows(
            [User("go"), Calls(Call("c1")), Calls(Answer("c1"), Marked("c1", new CompactionMark(900, 120)), Failing("c1"))], replyInProgress: true);

        Describe(TurnLayout.Segments(rows[^1].Activity!, "k", live: true)).ShouldBe(["k[c1]→900:120", "k/after/c1[Error]live?"]);
    }

    // A mark for a call this reply's row does not hold (a turn carried on from another's round) is no
    // call to draw: it would be a card with no name.
    [Fact]
    public void AMarkWhoseCallTheReplyDoesNotHold_IsNotDrawn()
    {
        var rows = TurnLayout.Rows(
            [User("go"), Calls(Marked("elsewhere", new CompactionMark(900, 120)), Failing("elsewhere too")) with { MessageId = "tools" }, Calls(Call("c1"))],
            replyInProgress: true);

        Describe(rows[^1]).ShouldBe(["c1:running"]);
    }

    private static TurnStep Outlined(TurnStep step) => step.Tool is { } tool
        ? new TurnStep(Tool: tool with { Arguments = null, Result = null })
        : new TurnStep(Reasoning: "");

    private static ChatMessageModel Outlined(ChatMessageModel message) => message with
    {
        Steps = message.Steps?.Select(Outlined).ToList(),
        StepsAfter = message.StepsAfter?.Select(Outlined).ToList(),
        StepsOutlined = true
    };

    // A conversation opened on its outline draws the groups its detail would, folded lines and all, so that
    // reading the detail of an opened one moves nothing; each step says whose detail it stands for.
    [Fact]
    public void AnOutlinedReply_IsLaidOutAsItsDetailIs_EachStepNamingTheMessageItsDetailIsReadBy()
    {
        ChatMessageModel[] whole =
        [
            User("go"),
            Says("let me look", "m1") with
            {
                EntryId = "e1", Steps = [new TurnStep(Reasoning: "hmm"), new TurnStep(Tool: Call("c1").Merge(Answer("c1", ToolCallOutcome.Failed)))]
            },
            Says("done", "m2") with
            {
                EntryId = "e2",
                Steps =
                [
                    new TurnStep(Tool: Call("c2").Merge(Answer("c2")) with { Compacted = new CompactionMark(900, 120) }),
                    new TurnStep(Reasoning: "so")
                ],
                StepsAfter = null
            }
        ];

        var detailed = TurnLayout.Rows(whole)[^1];
        var outlined = TurnLayout.Rows([whole[0], Outlined(whole[1]), Outlined(whole[2])])[^1];

        Describe(outlined).ShouldBe(["think:", "c1:Failed", "said:let me look", "c2:Done", "think:"]);
        outlined.Activity!.Select(s => s.Kind).ShouldBe(detailed.Activity!.Select(s => s.Kind));
        outlined.Activity!.Select(s => s.OutlineOf).ShouldBe(["e1", "e1", null, "e2", "e2"]);
        detailed.Activity!.ShouldAllBe(s => s.OutlineOf == null);
        outlined.RunKey.ShouldBe(detailed.RunKey);
        var segments = TurnLayout.Segments(outlined.Activity!, "k", live: false, answered: true);
        segments.Select(s => s.Steps.Count).ShouldBe([4, 1]);
        segments.Select(s => ActivitySummary.Of(s.Steps, false, true)).Select(s => (s.Title, s.Failed))
            .ShouldBe(TurnLayout.Segments(detailed.Activity!, "k", live: false, answered: true)
                .Select(s => ActivitySummary.Of(s.Steps, false, true)).Select(s => (s.Title, s.Failed)));
    }

    [Fact]
    public void AnOutlineWhoseDetailCouldNotBeRead_SaysSoOnItsSteps()
    {
        var message = Outlined(Says("done", "m1") with { EntryId = "e1", Steps = [new TurnStep(Tool: Call("c1"))] });

        TurnLayout.Rows([User("go"), message with { StepsUnread = true }])[^1].Activity!.ShouldHaveSingleItem().Unread.ShouldBeTrue();
        TurnLayout.Rows([User("go"), message])[^1].Activity!.ShouldHaveSingleItem().Unread.ShouldBeFalse();
    }
}
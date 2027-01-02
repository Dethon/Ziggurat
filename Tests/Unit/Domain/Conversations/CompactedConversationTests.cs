using System.Text.Json;
using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Prompts;
using Domain.Skills;
using Domain.Tools.Todo;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Shouldly;
using Tests.Unit.Domain.Skills;

namespace Tests.Unit.Domain.Conversations;

public class CompactedConversationTests
{
    private static ChatMessage Calls(params string[] ids) =>
        new(ChatRole.Assistant, [.. ids.Select(id => (AIContent)new FunctionCallContent(id, "look"))]);

    private static ChatMessage Results(params string[] ids) =>
        new(ChatRole.Tool, [.. ids.Select(id => (AIContent)new FunctionResultContent(id, "seen"))]);

    // A reader is shown a round's calls in the order the model made them, and the round is over after
    // the last of those, whichever of them answered last.
    [Fact]
    public void TheCallARoundIsShownToEndOn_IsTheLastTheModelMadeInIt()
    {
        List<ChatMessage> line =
        [
            new(ChatRole.User, "go"), Calls("c1"), Results("c1"), Calls("c2", "c3", "c4"), Results("c4", "c2", "c3")
        ];

        CompactedConversation.EndOf(line).ShouldBe("c3");
        CompactedConversation.LastCallOfRound(line, "c3").ShouldBe("c4");
        CompactedConversation.LastCallOfRound(line, "c1").ShouldBe("c1");
    }

    [Fact]
    public void ACallTheLineDoesNotHold_IsItsOwnRoundsEnd()
    {
        CompactedConversation.LastCallOfRound([new(ChatRole.User, "go"), Results("c9")], "c9").ShouldBe("c9");
    }

    // A summary paraphrases, and one written of the one before it paraphrases that: what the person
    // asked for and every correction they made are read beside it in their own words, as Codex keeps
    // them (2026-12-18). Theirs alone: neither Continue's hidden ask nor /compact is anybody's words,
    // and the turn's own message, kept after the summary, is not said twice. A steer starts a turn, so
    // the message it steered is among the words rather than lost to the summary.
    [Fact]
    public void ASummary_IsReadAfterThePersonsOwnMessages_WordForWord()
    {
        var carryOn = Person("carry on");
        carryOn.MarkContinuation();
        var compact = Person("/compact");
        compact.MarkCompaction();
        List<ChatMessage> line =
        [
            new(ChatRole.System, "rules"), Person("hola"), new(ChatRole.Assistant, "Hola!"), compact, new(ChatRole.Assistant, "Summarised."),
            Person("make it blue"), Calls("c1"), Results("c1"), carryOn, Calls("c2"), Results("c2"), Person("no, green"), Calls("c3"), Results("c3")
        ];

        var read = CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c3", "what was done"));

        read.Select(m => m.Text).ShouldBe(
            ["rules", "hola", "make it blue", CompactionPrompt.SummarisedAfterWords("what was done"), "no, green"]);
    }

    // Cut to a smaller model's window, a conversation lost the summary of everything before it, and the next
    // summary, asked of what was left, was kept in its place: what the first one said was gone for good.
    [Fact]
    public void ASummary_IsNeverCutToMakeRoom()
    {
        List<ChatMessage> line =
        [
            new(ChatRole.System, "rules"), Person("make it blue"), Calls("c1"), Results("c1"),
            .. Enumerable.Range(0, 20).SelectMany(i => new[]
            {
                new ChatMessage(ChatRole.Assistant, new string('x', 4_000)), Person($"and then {i}")
            })
        ];

        var kept = MessageTruncator.Truncate(
            CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done")), 5_000,
            out var dropped, out _, out _, out _);

        dropped.ShouldBeGreaterThan(3);
        kept.ShouldContain(m => m.Text.Contains("what was done"));
        kept[^1].Text.ShouldBe("and then 19");
    }

    // Copies of what was said and nothing else: the host's, as every note before the turn is, so nothing
    // that reads a message's model or effort (PersistentTurnNote) takes one for the person's turn. The
    // recall block a message is decorated with was the memory of its moment, and is left out; who said
    // it and when is kept.
    [Fact]
    public void ThePersonsWords_AreTheHostsCopiesOfWhatWasSaid_WithoutTheRecallBlockOrASideChatsNote()
    {
        var said = Person("make it blue");
        said.SetModel("openai/gpt-6.3-astra");
        said.SetSenderId("household");
        said.SetMemoryContext(new MemoryContext([], new PersonalityProfile
        {
            UserId = "household", Summary = "Brief communicator", LastUpdated = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero)
        }));
        said.SetSideChat(new SideChatNote(ReadsMain: true, Replying: true, UnderWay: "assistant: Three failed."));
        var heading = new ChatMessage(ChatRole.User, []);
        heading.MarkMainChatsNews();
        List<ChatMessage> line =
        [
            TurnDecoration.Apply(said, TimeZoneInfo.Utc), new(ChatRole.Assistant, "ok"), TurnDecoration.Apply(heading, TimeZoneInfo.Utc),
            Person("go"), Calls("c1"), Results("c1")
        ];

        var read = CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done"));

        read.ShouldNotContain(m => m.Text == SideChatPrompt.News);
        var kept = read[0];
        kept.Text.ShouldBe("Message from household:\nmake it blue");
        kept.AdditionalProperties.ShouldBeNull();
    }

    // The newest first, as many as their budget holds: the one that no longer fits whole is cut in the
    // middle, where its start says what it was and its end usually what was asked, and any older is
    // left to the summary. A single message past the budget is the newest, and cut the same way.
    [Fact]
    public void ThePersonsWords_AreKeptNewestFirst_UpToTheirBudget_TheOldestKeptCutInTheMiddle()
    {
        var share = CompactedConversation.PersonsWordsTokens * 4 * 3 / 5;
        var oldest = new string('a', share);
        var older = "b-start " + new string('b', share) + " b-end";
        var newer = new string('c', share);
        List<ChatMessage> line =
        [
            Person(oldest), new(ChatRole.Assistant, "ok"), Person(older), new(ChatRole.Assistant, "ok"), Person(newer), new(ChatRole.Assistant, "ok"),
            Person("go"), Calls("c1"), Results("c1")
        ];

        var read = CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done"));

        read.Select(m => m.Text).Skip(1).ShouldBe([newer, CompactionPrompt.SummarisedAfterWords("what was done"), "go"]);
        read[0].Text.ShouldStartWith("b-start ");
        read[0].Text.ShouldEndWith(" b-end");
        read[0].Text.ShouldContain(CompactionPrompt.Cut);
        (PromptTokens.Estimate(read[0].Text) + PromptTokens.Estimate(newer)).ShouldBeLessThanOrEqualTo(
            CompactedConversation.PersonsWordsTokens + PromptTokens.Estimate(CompactionPrompt.Cut) + 2);
    }

    // Nothing of the person's before the summary's end: it reads as it always did.
    [Fact]
    public void ASummaryOfNoneOfThePersonsWords_IsReadAlone()
    {
        List<ChatMessage> line = [Person("make it blue"), Calls("c1"), Results("c1")];

        CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done")).Select(m => m.Text)
            .ShouldBe([CompactionPrompt.Summarised("what was done"), "make it blue"]);
    }

    // A skill is loaded once for the life of a conversation: the model is told never to load it again, and the host never
    // offers one the line holds (SkillLoadTool.LoadedIn). Covered by a summary, its text was gone from what the model read
    // and nothing brought it back.
    [Fact]
    public void TheSkillsASummaryCovers_AreReadAheadOfIt_WordForWord_EachOnce_AndNeverCut()
    {
        List<ChatMessage> line =
        [
            new(ChatRole.System, "rules"), Person("turn it on"),
            .. SkillLoadTool.AsLoaded([TestSkills.Home], "preload-1a2b3c4d"), new(ChatRole.Assistant, "On."),
            Person("and a timer"), .. SkillLoadTool.AsLoaded([TestSkills.Timers], "call"), Calls("c1"), Results("c1")
        ];

        var read = CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done"));

        read.Select(m => m.Text).ShouldBe(
        [
            "rules", CompactionPrompt.SkillsKept([SkillLoadTool.Wrapped(TestSkills.Home), SkillLoadTool.Wrapped(TestSkills.Timers)]),
            "turn it on", CompactionPrompt.SummarisedAfterWords("what was done"), "and a timer"
        ]);
        read[1].Role.ShouldBe(ChatRole.User);
        read[1].IsSummary().ShouldBeTrue();
    }

    // Loaded again, by a build that let it or by a model that would not be told: read as it was last. One loaded after
    // the summary's end is where it was loaded, and what a load that failed answered is no skill.
    [Fact]
    public void ASkillLoadedTwice_IsReadOnce_AndOneTheSummaryDoesNotCover_StaysWhereItWasLoaded()
    {
        var older = TestSkills.Skill(TestSkills.Home.Name, "Lights.", "how it was");
        List<ChatMessage> line =
        [
            Person("go"), .. SkillLoadTool.AsLoaded([older], "a"), .. SkillLoadTool.AsLoaded([TestSkills.Home], "b"),
            new(ChatRole.Assistant, [new FunctionCallContent("e", SkillLoadTool.Name, new Dictionary<string, object?> { [SkillLoadTool.SkillNameParameter] = "none" })]),
            new(ChatRole.Tool, [new FunctionResultContent("e", "Error: Skill 'none' not found.")]),
            Calls("c1"), Results("c1"), .. SkillLoadTool.AsLoaded([TestSkills.Timers], "d")
        ];

        var read = CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done"));

        read[0].Text.ShouldBe(CompactionPrompt.SkillsKept([SkillLoadTool.Wrapped(TestSkills.Home)]));
        read[^1].Contents.OfType<FunctionResultContent>().Single().Result.ShouldBe(SkillLoadTool.Wrapped(TestSkills.Timers));
    }

    private static IReadOnlyList<ChatMessage> Todos(string callId, params (string Content, string Status)[] items) =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent(callId, TodoTools.Write)]),
        new(ChatRole.Tool, [new FunctionResultContent(callId, JsonSerializer.SerializeToElement(new
        {
            todos = items.Select((i, at) => new { item = at + 1, content = i.Content, status = i.Status })
        }))])
    ];

    // What is done and what is left is said exactly where a summary says it in passing: Codex carries its list into none,
    // and its users saw finished work begun again. After the summary, whose words say the person's stand just above it.
    [Fact]
    public void TheToDoListASummaryCovers_IsReadAfterIt_AsItWasLastWritten()
    {
        List<ChatMessage> line =
        [
            Person("make a dragon"), .. Todos("t1", ("model it", "in_progress"), ("paint it", "pending")),
            .. Todos("t2", ("model it", "completed"), ("paint it", "in_progress")), Calls("c1"), Results("c1"),
            .. Todos("t3", ("model it", "completed"), ("paint it", "completed"))
        ];

        var read = CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done"));

        read.Take(3).Select(m => m.Text).ShouldBe(
        [
            CompactionPrompt.Summarised("what was done"),
            CompactionPrompt.TodosKept(new TodoList([new(1, "model it", TodoStatus.Completed), new(2, "paint it", TodoStatus.InProgress)])),
            "make a dragon"
        ]);
        read[1].Role.ShouldBe(ChatRole.User);
        read[1].IsSummary().ShouldBeTrue();
        read[1].Text.ShouldContain("1. completed: model it\n2. in_progress: paint it");
        read.Count.ShouldBe(5);
    }

    [Fact]
    public void AToDoListCleared_IsNotReadAfterASummary()
    {
        List<ChatMessage> line = [Person("go"), .. Todos("t1", ("paint it", "pending")), .. Todos("t2"), Calls("c1"), Results("c1")];

        CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done")).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASummary_SaysWhereTheRestIs_WhereTheModelCanLook(bool canLookBack)
    {
        List<ChatMessage> line = [Person("go"), Calls("c1"), Results("c1"), Person("and now?")];

        var read = CompactedConversation.AsRead(line, ConversationCompaction.AfterCall("c1", "what was done"), canLookBack);

        var summary = CompactionPrompt.Summarised("what was done");
        read[0].Text.ShouldBe(canLookBack ? $"{summary}\n\n{CompactionPrompt.KeptInFull}" : summary);
    }

    private static ChatMessage Person(string text) => new(ChatRole.User, text);
}
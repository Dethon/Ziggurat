using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Domain.Prompts;
using Domain.Skills;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using Tests.Unit.Domain.Skills;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// A long turn sends its whole conversation again with every request. Past the model's window the oldest
// rounds were cut, a few more on each request, so the model lost its early work with no word of it and
// the prompt cached before the cut was thrown away every time. Grown past a size well under the window,
// the turn is asked once for its own summary instead, at whatever effort it is worked, and reads the
// person's latest messages before it word for word, that, the turn's message and what came after,
// until it has grown that much again. A turn's first request past the size is sent after the summary
// of the turns before it.
public class OpenRouterChatClientCompactionTests
{
    private const string Astra = "openai/gpt-6.3-astra";
    private static readonly AgentKey _conversation = new("7:1", "jonas");

    // Long enough to be a handoff: a line or two is taken for none (ASummaryTooShortToBeOne).
    private static readonly string _summary = "SUMMARY: one render done, the outline is still thin. " + new string('s', 400);

    private readonly Kept _kept = new();

    [Fact]
    public async Task APersistentTurnGrownPastTheSize_IsAskedForItsSummary_AndCarriesOnFromIt()
    {
        var wire = new Wire(Said(_summary), Said("ok"));
        var messages = AWorkedTurn();

        await Client(wire).GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        wire.Bodies.Count.ShouldBe(2);
        var asked = wire.Bodies[0];
        asked["tool_choice"]!.GetValue<string>().ShouldBe("none");
        Kinds(asked).ShouldContain("function_call_output");
        Texts(asked)[^1].ShouldBe(CompactionPrompt.Ask);

        var carriedOn = wire.Bodies[1];
        Kinds(carriedOn).ShouldBe(["reasoning_deadline", "message", "message", "message", "message", "configuration_update"], carriedOn.ToJsonString());
        var read = Texts(carriedOn);
        read[0].ShouldBe("hello");
        read[1].ShouldBe(CompactionPrompt.SummarisedAfterWords(_summary));
        read[2].ShouldStartWith(PersistentTurnNote.Lead);
        read[3].ShouldBe("make the animation as good as you can");

        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldNotBeNull().ShouldSatisfyAllConditions(
            kept => kept.Summary.ShouldBe(_summary),
            kept => kept.AfterCallId.ShouldBe("c1"),
            kept => kept.ThroughTurnId.ShouldBeNull());
        messages.Count.ShouldBe(5);
    }

    // The request that will read the summary waits while it is written, and whoever reads the reply is
    // told so as it begins and again once it is written, on the call the round ended with: the page's
    // reply would otherwise stand still for as long as the summary takes, and never say it was read
    // through one. What was said is kept with the summary, for a conversation read again later.
    [Fact]
    public async Task ASummaryWrittenMidTurn_IsSaidBesideTheReply_AsItBeginsAndOnceWritten_AndKeptWithIt()
    {
        var said = new List<AgentResponseUpdate>();
        var messages = AWorkedTurn();

        var updates = await Client(new Wire(Said(_summary), Said("ok")))
            .GetStreamingResponseAsync(messages, Persistent(said.Add)).ToListAsync();

        var marks = said.Select(u => u.Contents.ShouldHaveSingleItem().ShouldBeOfType<ConversationCompactedContent>()).ToList();
        marks.Select(m => m.CallId).ShouldBe(["c1", "c1"]);
        marks[0].Mark.InProgress.ShouldBeTrue();
        marks[1].Mark.IsWritten.ShouldBeTrue();
        marks[1].Mark.TokensBefore.ShouldBe(marks[0].Mark.TokensBefore);
        marks[1].Mark.TokensAfter!.Value.ShouldBeLessThan(marks[1].Mark.TokensBefore);
        updates.SelectMany(u => u.Contents).OfType<ConversationCompactedContent>().ShouldBeEmpty();
        (await _kept.FindAsync(_conversation.ToString(), default))!.Marks.ShouldNotBeNull().ShouldHaveSingleItem()
            .ShouldBe(new KeyValuePair<string, CompactionMark>("c1", marks[1].Mark));
    }

    // A round of several calls is shown to end on the last the model made, whichever answered last.
    [Fact]
    public async Task ASummaryAfterARoundOfSeveralCalls_IsSaidOnTheLastTheModelMade()
    {
        var said = new List<AgentResponseUpdate>();
        List<ChatMessage> messages =
        [
            Persistently("make the animation as good as you can"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "look"), new FunctionCallContent("c2", "look")]),
            new(ChatRole.Tool, [new FunctionResultContent("c2", new string('x', 8_000)), new FunctionResultContent("c1", "seen")])
        ];

        await Client(new Wire(Said(_summary), Said("ok"))).GetStreamingResponseAsync(messages, Persistent(said.Add)).ToListAsync();

        said.SelectMany(u => u.Contents).OfType<ConversationCompactedContent>().Select(c => c.CallId).ShouldBe(["c2", "c2"]);
        (await _kept.FindAsync(_conversation.ToString(), default))!.ShouldSatisfyAllConditions(
            kept => kept.AfterCallId.ShouldBe("c1"),
            kept => kept.Marks.ShouldNotBeNull().Keys.ShouldBe(["c2"]));
    }

    [Fact]
    public async Task ASummaryThatDidNotCome_IsTakenBack_AndNothingIsKeptOfIt()
    {
        var said = new List<AgentResponseUpdate>();

        await Client(new Wire(Said("Rendered once; carrying on."), Said("ok")))
            .GetStreamingResponseAsync(AWorkedTurn(), Persistent(said.Add)).ToListAsync();

        var marks = said.SelectMany(u => u.Contents).OfType<ConversationCompactedContent>().Select(c => c.Mark).ToList();
        marks.Count.ShouldBe(2);
        marks[0].InProgress.ShouldBeTrue();
        marks[1].Withdrawn.ShouldBeTrue();
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBeNull();
    }

    // The store keeps the latest summary alone, and a long turn is summarised more than once: each
    // later one carries on where the ones before it were written, for as long as the conversation holds
    // their calls. One whose call was edited or rerolled away is dropped with it.
    [Fact]
    public async Task ALaterSummary_KeepsWhereTheEarlierOnesWereWritten_WhileTheConversationHoldsTheirCalls()
    {
        await _kept.KeepAsync(
            _conversation.ToString(),
            ConversationCompaction.AfterCall("gone", "of a line since rerolled") with
            {
                Marks = new Dictionary<string, CompactionMark> { ["gone"] = new(700, 90) }
            },
            default);
        var wire = new Wire(Said(_summary), Said("ok"), Said(_summary + " And thicker."), Said("ok"));
        var client = Client(wire);
        var messages = AWorkedTurn();
        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "look")]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c2", new string('y', 8_000))]));
        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        wire.Bodies.Count.ShouldBe(4);
        (await _kept.FindAsync(_conversation.ToString(), default))!.ShouldSatisfyAllConditions(
            kept => kept.AfterCallId.ShouldBe("c2"),
            kept => kept.Marks.ShouldNotBeNull().Keys.Order().ShouldBe(["c1", "c2"]));
    }

    // What the provider cached of the summarised conversation holds until the next summary: every
    // request between sends the same summary, the same message, and what came after in order.
    [Fact]
    public async Task TheRequestsAfterASummary_SendWhatTheLastDid_AndWhatCameAfter()
    {
        var first = new Wire(Said(_summary), Said("ok"));
        var messages = AWorkedTurn();
        await Client(first).GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "look")]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c2", "thicker now")]));
        var next = new Wire(Said("ok"));
        await Client(next).GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        var before = first.Bodies[1]["input"]!.AsArray();
        var after = next.Bodies.ShouldHaveSingleItem()["input"]!.AsArray();
        Kinds(next.Bodies[0]).ShouldBe(
            ["reasoning_deadline", "message", "message", "message", "message", "function_call", "function_call_output", "configuration_update"]);
        after.Take(5).Select(i => i!.ToJsonString()).ShouldBe(before.Take(5).Select(i => i!.ToJsonString()));
        Calls(next.Bodies[0], "function_call_output").ShouldBe(Calls(next.Bodies[0], "function_call"));
    }

    // What no summary covers can itself be over the size (the instructions, the person's message and
    // its files, the summary): the turn is then not asked for another on every round, each a request of
    // its own, but once it has grown half the size again.
    [Fact]
    public async Task ASummaryThatLeavesTheConversationOverItsSize_IsNotWrittenAgainOnTheNextRound()
    {
        var wire = new Wire(Said(_summary), Said("ok"));
        var client = Client(wire, compactAt: 50);
        var messages = AWorkedTurn();
        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "look")]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c2", "thicker now")]));
        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        wire.Bodies.Count.ShouldBe(3);
        Texts(wire.Bodies[2]).ShouldNotContain(CompactionPrompt.Ask);
        (await _kept.FindAsync(_conversation.ToString(), default))!.AfterCallId.ShouldBe("c1");
    }

    // Nothing is lost to a summary that did not come: the conversation goes whole, as it did, and the
    // next request does not pay for another try at once.
    [Theory]
    [InlineData("nothing")]
    [InlineData("a line")]
    [InlineData("a refusal")]
    public async Task ASummaryThatDidNotCome_LeavesTheConversationWhole_AndIsNotAskedForAgainAtOnce(string answered)
    {
        var wire = new Wire(
            answered switch { "nothing" => SaidNothing, "a line" => Said("Rendered once; carrying on."), _ => null }, Said("ok"), Said("ok"));
        var client = Client(wire);
        var messages = AWorkedTurn();

        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();
        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        wire.Bodies.Count.ShouldBe(3);
        Kinds(wire.Bodies[1]).ShouldContain("function_call_output");
        Kinds(wire.Bodies[2]).ShouldContain("function_call_output");
        Texts(wire.Bodies[2]).ShouldNotContain(CompactionPrompt.Ask);
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBeNull();
    }

    // What a model that ran out of room had written is the start of a handoff, however long: read in place of
    // the conversation it would lose whatever it had not reached. It is billed as any answer is.
    [Fact]
    public async Task ASummaryThatRanOutOfRoom_IsNotKept_AndIsBilled()
    {
        List<MetricEvent> told = [];
        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(told.Add);
        var wire = new ScriptedResponses(
            ScriptedResponses.Whole(ScriptedResponses.Word(_summary), ScriptedResponses.CutShort()),
            ScriptedResponses.Whole(ScriptedResponses.Word("ok"), ScriptedResponses.Completed()));

        await Client(wire, metrics: metrics.Object).GetStreamingResponseAsync(AWorkedTurn(), Persistent()).ToListAsync();

        wire.Asked.Count.ShouldBe(2);
        Kinds(wire.Asked[1]).ShouldContain("function_call_output");
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBeNull();
        told.OfType<TokenUsageEvent>().Select(b => (b.InputTokens, b.OutputTokens)).ShouldBe([(18, 2), (18, 2)]);
    }

    // A host that could not be reached on any try is all of its tries thrown together: it does not end the turn.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ASummaryThatFailedOnTheWire_LeavesTheConversationWhole(int retries)
    {
        var wire = new Wire(
            [.. Enumerable.Repeat<object?>(new Func<Exception>(() => new HttpRequestException("No route to host.")), retries + 1), Said("ok")]);

        await Client(wire, maxRetries: retries).GetStreamingResponseAsync(AWorkedTurn(), Persistent()).ToListAsync();

        wire.Bodies.Count.ShouldBe(retries + 2);
        Kinds(wire.Bodies[^1]).ShouldContain("function_call_output");
    }

    // The host's silence is a cancellation nobody asked for, and does not end the turn. The turn stands still
    // for as long as a summary is waited on, and a host silent for all of that is not asked the same again.
    [Fact]
    public async Task ASummaryTheHostIsSilentOver_IsAskedForOnce_AndLeavesTheConversationWhole()
    {
        var wait = TimeSpan.FromMilliseconds(500);
        var host = new SilentOverSummaries(Timeout.InfiniteTimeSpan);

        await Client(host, answerWithin: wait, summaryWithin: wait).GetStreamingResponseAsync(AWorkedTurn(), Persistent()).ToListAsync();

        host.SummariesAsked.ShouldBe(1);
        Kinds(host.LastTurn!).ShouldContain("function_call_output");
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBeNull();
    }

    [Fact]
    public async Task ASummaryThoughtOverForLongerThanATurnIsWaitedOn_IsWaitedFor()
    {
        var host = new SilentOverSummaries(TimeSpan.FromMilliseconds(1500));

        await Client(host, answerWithin: TimeSpan.FromMilliseconds(500)).GetStreamingResponseAsync(AWorkedTurn(), Persistent()).ToListAsync();

        host.SummariesAsked.ShouldBe(1);
        (await _kept.FindAsync(_conversation.ToString(), default))!.Summary.ShouldBe(_summary);
        Texts(host.LastTurn!).ShouldContain(CompactionPrompt.SummarisedAfterWords(_summary));
    }

    [Fact]
    public async Task TheTurnsOwnStop_WhileItsSummaryIsAsked_StopsTheTurn()
    {
        using var stop = new CancellationTokenSource();
        var wire = new Wire(
            new Func<Exception>(() =>
            {
                stop.Cancel();
                return new TaskCanceledException("stopped");
            }),
            Said("ok"));

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await Client(wire, maxRetries: 0).GetStreamingResponseAsync(AWorkedTurn(), Persistent(), stop.Token).ToListAsync());

        wire.Bodies.ShouldHaveSingleItem();
    }

    // The size is every turn's, whatever effort it is worked at. It was persistent mode's alone, and a
    // conversation worked at a fixed effort went on past it to 328,000 tokens, sent whole on every
    // request and billed whole, uncached, when its payer changed (2026-12-17).
    [Fact]
    public async Task ATurnAtAFixedEffort_IsSummarisedAtTheSameSize_AndCarriesOnFromIt()
    {
        var wire = new Wire(Said(_summary), Said("ok"));

        await Client(wire).GetStreamingResponseAsync(AWorkedTurn(persistently: false), AtAFixedEffort()).ToListAsync();

        wire.Bodies.Count.ShouldBe(2);
        wire.Bodies[0]["tool_choice"]!.GetValue<string>().ShouldBe("none");
        wire.Bodies[0]["reasoning"]!.ToJsonString().ShouldBe(wire.Bodies[1]["reasoning"]!.ToJsonString());
        Texts(wire.Bodies[0])[^1].ShouldBe(CompactionPrompt.Ask);
        Texts(wire.Bodies[1]).ShouldBe(["hello", CompactionPrompt.SummarisedAfterWords(_summary), "make the animation as good as you can"]);
        (await _kept.FindAsync(_conversation.ToString(), default))!.AfterCallId.ShouldBe("c1");
    }

    // The size is the model's a request goes to: a conversation moved to a model with a smaller one is
    // summarised on it, and not before.
    [Fact]
    public async Task AConversation_IsSummarisedAtTheSizeOfTheModelItIsOn()
    {
        var wire = new Wire(Said("ok"), Said(_summary), Said("ok"));
        var client = ClientSizedBy(model => model == Astra ? 500 : 50_000, wire);
        var elsewhere = AtAFixedEffort();
        elsewhere.ModelId = "z-ai/glm-5.3";

        await client.GetStreamingResponseAsync(AWorkedTurn(persistently: false), elsewhere).ToListAsync();
        wire.Bodies.Count.ShouldBe(1);
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBeNull();

        await client.GetStreamingResponseAsync(AWorkedTurn(persistently: false), AtAFixedEffort()).ToListAsync();
        wire.Bodies.Count.ShouldBe(3);
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ATurnUnderTheSize_IsNotSummarised_ButReadsTheSummaryItsConversationHas()
    {
        var whole = new Wire(Said("ok"));
        await Client(whole, compactAt: 50_000).GetStreamingResponseAsync(AWorkedTurn(persistently: false), AtAFixedEffort()).ToListAsync();
        Kinds(whole.Bodies.ShouldHaveSingleItem()).ShouldContain("function_call_output");

        await _kept.KeepAsync(_conversation.ToString(), ConversationCompaction.AfterCall("c1", _summary), default);
        var summarised = new Wire(Said("ok"));
        await Client(summarised, compactAt: 50_000).GetStreamingResponseAsync(
            [.. AWorkedTurn(persistently: false), new(ChatRole.Assistant, "Done."), new(ChatRole.User, "thanks")], AtAFixedEffort()).ToListAsync();

        Texts(summarised.Bodies.ShouldHaveSingleItem()).ShouldBe(
            ["hello", CompactionPrompt.SummarisedAfterWords(_summary), "make the animation as good as you can", "Done.", "thanks"]);
    }

    // Both ways a skill is loaded, by the host's note and by the model's call, end in one message ahead of the summary, and
    // the next summary leaves that as it was: the provider has it cached.
    [Fact]
    public async Task ASkillLoadedBeforeASummary_IsStillRead_AndReadsTheSameAfterTheNext()
    {
        var wire = new Wire(Said(_summary), Said("ok"), Said(_summary + " And thicker."), Said("ok"));
        var client = Client(wire);
        List<ChatMessage> messages = [.. AWorkedTurn(persistently: false)];
        messages.InsertRange(messages.FindIndex(m => m.Role == ChatRole.User) + 1, SkillLoadTool.AsLoaded([TestSkills.Home], "preload-1a2b3c4d"));
        await client.GetStreamingResponseAsync(messages, AtAFixedEffort()).ToListAsync();

        messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c2", "look")]));
        messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c2", new string('y', 8_000))]));
        await client.GetStreamingResponseAsync(messages, AtAFixedEffort()).ToListAsync();

        wire.Bodies.Count.ShouldBe(4);
        var kept = CompactionPrompt.SkillsKept([SkillLoadTool.Wrapped(TestSkills.Home)]);
        Texts(wire.Bodies[1])[0].ShouldBe(kept);
        Texts(wire.Bodies[3])[0].ShouldBe(kept);
        Texts(wire.Bodies[3]).Count(text => text.Contains("Call the house.")).ShouldBe(1);
    }

    // A turn summarised midway is the long one, and the next message is the one that must not pay for
    // it again: the summary goes on being read with that turn's own message after it, the mode's rules
    // ahead of that, so the request begins with the turn's last one item for item. Codex's own
    // summaries keep the person's messages and the mode's instructions the same way (2026-12-15). Left
    // to stand for the message too once the turn was over, the summary was followed by something else
    // and everything after it was sent as new.
    [Fact]
    public async Task AFollowUpToATurnSummarisedMidway_IsSentThatTurnAsItWasLastSent()
    {
        var wire = new Wire(Said(_summary), Said("ok"), Said("ok"));
        var client = Client(wire);
        var messages = AWorkedTurn();
        await client.GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        await client.GetStreamingResponseAsync(
            [.. messages, new(ChatRole.Assistant, "Done."), Persistently("now the walk cycle")], Persistent()).ToListAsync();

        var last = wire.Bodies[1]["input"]!.AsArray().Select(i => i!.ToJsonString()).ToList();
        var next = wire.Bodies[2]["input"]!.AsArray().Select(i => i!.ToJsonString()).ToList();
        Texts(wire.Bodies[1]).Count.ShouldBe(4);
        Texts(wire.Bodies[2]).ShouldBe([.. Texts(wire.Bodies[1]), "Done.", "now the walk cycle"]);
        next.Take(last.Count - 1).ShouldBe(last.Take(last.Count - 1));
    }

    // A conversation that grew past the size between turns (talk with no tools, a turn that passed it
    // in one request) was never summarised, only cut at the window. A turn's first request past the
    // size is asked for the summary of every turn before it, as Codex summarises before a turn, and its
    // own message is read after that: the summary ends with the turn before, by the name that turn's
    // message was kept under, and holds nothing of this one.
    [Fact]
    public async Task ATurnsFirstRequest_PastTheSize_IsSentAfterTheSummaryOfTheTurnsBefore()
    {
        var wire = new Wire(Said(_summary), Said("ok"));

        await Client(wire).GetStreamingResponseAsync(
            [.. AWorkedTurn(persistently: false), new(ChatRole.Assistant, "Done."), new(ChatRole.User, "now the walk cycle")],
            AtAFixedEffort()).ToListAsync();

        wire.Bodies.Count.ShouldBe(2);
        Texts(wire.Bodies[0])[^1].ShouldBe(CompactionPrompt.Ask);
        Texts(wire.Bodies[0]).ShouldNotContain("now the walk cycle");
        Kinds(wire.Bodies[0]).ShouldContain("function_call_output");
        Texts(wire.Bodies[1]).ShouldBe(
            ["hello", "make the animation as good as you can", CompactionPrompt.SummarisedAfterWords(_summary), "now the walk cycle"]);
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBe(ConversationCompaction.OfTurn("turn-1", _summary));
    }

    // Messages that open a turn together (steers waiting at a turn's end, a message stopped before its
    // answer) are all this turn's: the summary stands for none of them, and each is read after it.
    [Fact]
    public async Task ATurnBegunByMoreThanOneMessage_IsSummarisedUpToTheFirstOfThem()
    {
        var wire = new Wire(Said(_summary), Said("ok"));

        await Client(wire).GetStreamingResponseAsync(
            [.. AWorkedTurn(persistently: false), new(ChatRole.Assistant, "Done."), new(ChatRole.User, "now the walk"), new(ChatRole.User, "cycle")],
            AtAFixedEffort()).ToListAsync();

        Texts(wire.Bodies[0]).ShouldNotContain("now the walk");
        Texts(wire.Bodies[1]).ShouldBe(
            ["hello", "make the animation as good as you can", CompactionPrompt.SummarisedAfterWords(_summary), "now the walk", "cycle"]);
        (await _kept.FindAsync(_conversation.ToString(), default))!.ThroughTurnId.ShouldBe("turn-1");
    }

    // The summary ends where a name finds it again: a conversation's first turn has no turn before it,
    // and a turn before it whose message was not kept under a name yet is nowhere to end one. Both are
    // sent whole and cut at the window, as before.
    [Theory]
    [InlineData("the first turn")]
    [InlineData("a turn before with no name")]
    public async Task ATurnsFirstRequest_WithNoNamedTurnBefore_IsNotSummarised(string when)
    {
        var wire = new Wire(Said("ok"));
        List<ChatMessage> messages = when == "the first turn"
            ? [new(ChatRole.User, new string('x', 8_000))]
            : [.. AWorkedTurn(persistently: false, named: false), new(ChatRole.Assistant, "Done."), new(ChatRole.User, "now the walk cycle")];

        await Client(wire).GetStreamingResponseAsync(messages, AtAFixedEffort()).ToListAsync();

        wire.Bodies.ShouldHaveSingleItem();
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBeNull();
    }

    // Past the size by this turn's own message (a long paste, a file) rather than by the turns before
    // it, a summary would stand for next to nothing and still be paid for: the turns before must weigh
    // at least half of what is sent.
    [Fact]
    public async Task ATurnsFirstRequest_PastTheSizeByItsOwnMessage_IsNotSummarised()
    {
        var wire = new Wire(Said("ok"));

        await Client(wire).GetStreamingResponseAsync(
            [.. AWorkedTurn(persistently: false), new(ChatRole.Assistant, "Done."), new(ChatRole.User, new string('w', 12_000))],
            AtAFixedEffort()).ToListAsync();

        wire.Bodies.ShouldHaveSingleItem();
    }

    // The mode's rules are said ahead of the message it began with: once a summary stands for that one,
    // its copy among the person's words is the host's, and the rules are said again ahead of the turn's
    // own message.
    [Fact]
    public async Task ATurnsFirstRequest_SummarisedBeforeIt_AtThePersistentEffort_IsToldTheModesRulesAgain()
    {
        var wire = new Wire(Said(_summary), Said("ok"));

        await Client(wire).GetStreamingResponseAsync(
            [.. AWorkedTurn(), new(ChatRole.Assistant, "Done."), Persistently("now the walk cycle")], Persistent()).ToListAsync();

        Kinds(wire.Bodies[1]).ShouldBe(["reasoning_deadline", "message", "message", "message", "message", "message", "configuration_update"]);
        var read = Texts(wire.Bodies[1]);
        read[..3].ShouldBe(["hello", "make the animation as good as you can", CompactionPrompt.SummarisedAfterWords(_summary)]);
        read[3].ShouldStartWith(PersistentTurnNote.Lead);
        read[4].ShouldBe("now the walk cycle");
    }

    // Unasked for, it is a saving like the summary a turn at work is asked for: one that did not come
    // costs the turn nothing, and the next request does not pay for another try at once.
    [Fact]
    public async Task ASummaryBeforeATurnThatDidNotCome_LeavesTheConversationWhole_AndIsNotAskedForAgainAtOnce()
    {
        var wire = new Wire(Said("Rendered once; carrying on."), Said("ok"));
        var client = Client(wire);
        List<ChatMessage> messages =
            [.. AWorkedTurn(persistently: false), new(ChatRole.Assistant, "Done."), new(ChatRole.User, "now the walk cycle")];

        await client.GetStreamingResponseAsync(messages, AtAFixedEffort()).ToListAsync();
        await client.GetStreamingResponseAsync(messages, AtAFixedEffort()).ToListAsync();

        wire.Bodies.Count.ShouldBe(3);
        Kinds(wire.Bodies[1]).ShouldContain("function_call_output");
        Texts(wire.Bodies[2]).ShouldNotContain(CompactionPrompt.Ask);
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBeNull();
    }

    // Requests kept nowhere (a worker's run where nothing keeps one) are no history's: their client is
    // handed none (AgentSpec.OwnHistory), and reads and writes no summary.
    [Fact]
    public async Task AClientHandedNoHistory_NeitherReadsNorWritesASummary()
    {
        await _kept.KeepAsync(_conversation.ToString(), ConversationCompaction.AfterCall("c1", _summary), default);
        var wire = new Wire(Said("ok"));
        var client = new OpenRouterChatClient(
            "http://openrouter.test/api/v1", "or-key", Astra, transportHandler: wire, modelOwnEfforts: _ => [AgentConfigPatch.PersistentEffort]);

        await client.GetStreamingResponseAsync(AWorkedTurn(), Persistent()).ToListAsync();

        Kinds(wire.Bodies.ShouldHaveSingleItem()).ShouldContain("function_call_output");
    }

    // Edited away, forked or rerolled: a conversation that no longer holds the round its summary ended
    // on is read whole rather than from a summary of something else.
    [Fact]
    public async Task AConversationThatLostTheRoundItsSummaryEndedOn_IsReadWhole()
    {
        await _kept.KeepAsync(_conversation.ToString(), ConversationCompaction.AfterCall("c-gone", "SUMMARY: of another line."), default);
        var wire = new Wire(Said("ok"));

        await Client(wire, compactAt: null).GetStreamingResponseAsync(AWorkedTurn(), Persistent()).ToListAsync();

        Kinds(wire.Bodies.ShouldHaveSingleItem()).ShouldContain("function_call_output");
        wire.Bodies[0].ToJsonString().ShouldNotContain("of another line");
    }

    // /compact: the person asks for the summary themselves, of a conversation at rest. Any model, any
    // effort and no size: the turn is answered by the host, with what the summary did, and the model is
    // asked for the summary alone, of everything before the ask. The summary ends with that turn, so no
    // later turn reads the ask or its answer.
    [Fact]
    public async Task ASummaryAsk_SummarisesWhatCameBeforeIt_SaysSo_AndTheNextTurnReadsTheSummaryAlone()
    {
        var wire = new Wire(Said(_summary), Said("ok"));
        var client = Client(wire, compactAt: null);
        var messages = AConversationAskedForItsSummary();

        var answer = Answer(await client.GetStreamingResponseAsync(messages, AtAFixedEffort()).ToListAsync());

        var asked = wire.Bodies.ShouldHaveSingleItem();
        asked["tool_choice"]!.GetValue<string>().ShouldBe("none");
        Kinds(asked).ShouldContain("function_call_output");
        Texts(asked)[^1].ShouldBe(CompactionPrompt.Ask);
        Texts(asked).ShouldNotContain("/compact");
        answer.ShouldStartWith("Conversation summarised");
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBe(ConversationCompaction.OfTurn("ask-1", _summary));

        await client.GetStreamingResponseAsync(
            [.. messages, new(ChatRole.Assistant, answer), new(ChatRole.User, "now the walk cycle")], AtAFixedEffort()).ToListAsync();

        Texts(wire.Bodies[1]).ShouldBe(
            ["hello", "make the animation as good as you can", CompactionPrompt.SummarisedAfterWords(_summary), "now the walk cycle"]);
    }

    // The rules of persistent mode are for a turn the model works: the ask for a summary brings none,
    // whatever effort the picker stood on. A conversation that was worked in the mode is summarised as
    // it was sent, its rules where the mode began, so what was cached of it is read again.
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ASummaryAsk_AtThePersistentEffort_BringsNoneOfTheModesRules(bool workedPersistently, int timesSaid)
    {
        var wire = new Wire(Said(_summary));
        List<ChatMessage> messages = [.. AWorkedTurn(workedPersistently), new(ChatRole.Assistant, "Done."), ASummaryAsk("ask-1")];

        await Client(wire).GetStreamingResponseAsync(messages, Persistent()).ToListAsync();

        Texts(wire.Bodies.ShouldHaveSingleItem()).Count(text => text.StartsWith(PersistentTurnNote.Lead)).ShouldBe(timesSaid);
    }

    // Answered without a request, which would be paid for and say nothing: no conversation yet, nothing
    // said since the last summary, a conversation too short for a summary to save anything, and a client
    // that keeps no summary (a worker's, a harness's).
    [Theory]
    [InlineData("nothing before it", "Nothing to summarise")]
    [InlineData("nothing since the last", "Nothing to summarise")]
    [InlineData("a few words", "too short")]
    [InlineData("nowhere to keep it", "cannot be summarised")]
    public async Task ASummaryAsk_WithNothingToDo_IsAnsweredWithoutARequest(string when, string told)
    {
        var wire = new Wire(Said(_summary));
        var messages = when switch
        {
            "nothing before it" => [ASummaryAsk("ask-1")],
            "a few words" => [new(ChatRole.User, "hello"), new(ChatRole.Assistant, "Hello!"), ASummaryAsk("ask-1")],
            "nothing since the last" => [.. AConversationAskedForItsSummary(), new(ChatRole.Assistant, "Conversation summarised."), ASummaryAsk("ask-2")],
            _ => AConversationAskedForItsSummary()
        };
        if (when == "nothing since the last")
        {
            await _kept.KeepAsync(_conversation.ToString(), ConversationCompaction.OfTurn("ask-1", _summary), default);
        }

        var client = when == "nowhere to keep it"
            ? new OpenRouterChatClient("http://openrouter.test/api/v1", "or-key", Astra, transportHandler: wire)
            : Client(wire, compactAt: null);

        var answer = Answer(await client.GetStreamingResponseAsync(messages, AtAFixedEffort()).ToListAsync());

        wire.Bodies.ShouldBeEmpty();
        answer.ShouldContain(told);
    }

    [Fact]
    public async Task ASummaryAsk_WhoseSummaryDidNotCome_SaysWhy_AndKeepsNone()
    {
        var wire = new Wire(null, Said("ok"));

        var answer = Answer(
            await Client(wire, compactAt: null).GetStreamingResponseAsync(AConversationAskedForItsSummary(), AtAFixedEffort()).ToListAsync());

        wire.Bodies.ShouldHaveSingleItem();
        answer.ShouldStartWith("The conversation was not summarised");
        (await _kept.FindAsync(_conversation.ToString(), default)).ShouldBeNull();
    }

    // Past what its model holds, the ask is refused as an answer would be: it is cut to what the provider counted
    // and asked again, or the one way out of a conversation too long is refused for its length every time.
    [Fact]
    public async Task ASummaryAsk_RefusedAsTooLong_IsCutToWhatTheModelHolds_AndAskedAgain()
    {
        var wire = new Wire(
            (Func<HttpResponseMessage>)(() => Refused("prompt is too long: 3000 tokens > 2500 maximum")), Said(_summary));

        var answer = Answer(
            await Client(wire, compactAt: null).GetStreamingResponseAsync(ATwiceWorkedConversation(), AtAFixedEffort()).ToListAsync());

        answer.ShouldStartWith("Conversation summarised");
        wire.Bodies.Count.ShouldBe(2);
        Calls(wire.Bodies[0], "function_call_output").ShouldBe(["c1", "c2"]);
        Calls(wire.Bodies[1], "function_call_output").ShouldBe(["c2"]);
        Texts(wire.Bodies[1])[^1].ShouldBe(CompactionPrompt.Ask);
    }

    // The message a summary ended with was edited away, or its turn never kept: the conversation is read
    // whole, as with a round that is gone.
    [Fact]
    public async Task AConversationThatLostTheTurnItsSummaryEndedWith_IsReadWhole()
    {
        await _kept.KeepAsync(_conversation.ToString(), ConversationCompaction.OfTurn("ask-gone", "SUMMARY: of another line."), default);
        var wire = new Wire(Said("ok"));

        await Client(wire, compactAt: null).GetStreamingResponseAsync(AWorkedTurn(), AtAFixedEffort()).ToListAsync();

        Kinds(wire.Bodies.ShouldHaveSingleItem()).ShouldContain("function_call_output");
        wire.Bodies[0].ToJsonString().ShouldNotContain("of another line");
    }

    private static List<ChatMessage> AConversationAskedForItsSummary() =>
        [.. AWorkedTurn(), new(ChatRole.Assistant, "Done."), ASummaryAsk("ask-1")];

    private static List<ChatMessage> ATwiceWorkedConversation() =>
    [
        .. AWorkedTurn(), new(ChatRole.Assistant, "Done."),
        new(ChatRole.User, "now the walk cycle"),
        new(ChatRole.Assistant, [new FunctionCallContent("c2", "look")]),
        new(ChatRole.Tool, [new FunctionResultContent("c2", new string('y', 4_000))]),
        new(ChatRole.Assistant, "Walks."), ASummaryAsk("ask-1")
    ];

    // As the conversation group hands it over: marked, and named before it is kept.
    private static ChatMessage ASummaryAsk(string entryId)
    {
        var ask = new ChatMessage(ChatRole.User, "/compact");
        ask.MarkCompaction();
        ask.SetEntryId(entryId);
        return ask;
    }

    private static string Answer(IEnumerable<ChatResponseUpdate> updates) =>
        string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));

    // A turn's message as the agent keeps it where the turn is asked at this effort: with its name,
    // beside the model.
    private static ChatMessage Persistently(string text)
    {
        var message = new ChatMessage(ChatRole.User, text);
        message.SetModel(Astra);
        message.SetExactEffort(AgentConfigPatch.PersistentEffort);
        return message;
    }

    // Its message kept under a name, as the conversation group names one before it is kept.
    private static List<ChatMessage> AWorkedTurn(bool persistently = true, bool named = true)
    {
        var asked = persistently ? Persistently("make the animation as good as you can") : new(ChatRole.User, "make the animation as good as you can");
        if (named)
        {
            asked.SetEntryId("turn-1");
        }

        return
        [
            new(ChatRole.User, "hello"),
            new(ChatRole.Assistant, "Hello!"),
            asked,
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "look")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 8_000))])
        ];
    }

    private OpenRouterChatClient Client(
        HttpMessageHandler wire, int? compactAt = 500, int? maxRetries = null, TimeSpan? answerWithin = null, TimeSpan? summaryWithin = null,
        IMetricsPublisher? metrics = null) =>
        ClientSizedBy(_ => compactAt, wire, maxRetries, answerWithin, summaryWithin, metrics);

    private OpenRouterChatClient ClientSizedBy(
        Func<string, int?> compactAt, HttpMessageHandler wire, int? maxRetries = null, TimeSpan? answerWithin = null, TimeSpan? summaryWithin = null,
        IMetricsPublisher? metrics = null) =>
        new("http://openrouter.test/api/v1", "or-key", Astra, transportHandler: wire, maxRetries: maxRetries, metricsPublisher: metrics,
            modelOwnEfforts: _ => [AgentConfigPatch.PersistentEffort],
            answerWithin: answerWithin,
            summaries: new ConversationSummaries(_kept, _conversation.ToString(), compactAt)
            {
                AnswerWithin = summaryWithin ?? ConversationSummaries.DefaultAnswerWithin
            });

    private static ChatOptions Persistent(Action<AgentResponseUpdate>? saidBeside = null)
    {
        var options = AtAFixedEffort();
        options.AdditionalProperties![OpenRouterRequestOptions.ExactReasoningEffortKey] = AgentConfigPatch.PersistentEffort;
        if (saidBeside is not null)
        {
            options.AdditionalProperties[BesideReplyContent.OptionsKey] = saidBeside;
        }

        return options;
    }

    private static ChatOptions AtAFixedEffort() => new()
    {
        Reasoning = new ReasoningOptions { Effort = ReasoningEffort.ExtraHigh, Output = ReasoningOutput.Summary },
        Tools = [AIFunctionFactory.Create(() => "looked", "look", "Looks.")],
        AdditionalProperties = new AdditionalPropertiesDictionary
        {
            [ConversationContextMeta.OptionsKey] = new ConversationContext(
                _conversation.AgentId!, _conversation.ConversationId, "Dethon", new ReplyTarget("signalr", _conversation.ConversationId))
        }
    };

    private static List<string?> Kinds(JsonObject body) => [.. body["input"]!.AsArray().Select(i => i!["type"]?.GetValue<string>())];

    private static List<string> Texts(JsonObject body) =>
    [
        .. body["input"]!.AsArray()
            .Where(i => i!["type"]?.GetValue<string>() == "message")
            .Select(i => i!["content"]![0]!["text"]!.GetValue<string>())
    ];

    private static List<string> Calls(JsonObject body, string kind) =>
    [
        .. body["input"]!.AsArray()
            .Where(i => i!["type"]?.GetValue<string>() == kind)
            .Select(i => i!["call_id"]!.GetValue<string>())
    ];

    private static string Said(string text) =>
        $$$"""
        data: {"type":"response.created","response":{"id":"gen-1","object":"response","status":"in_progress","output":[]}}

        data: {"type":"response.output_item.added","output_index":0,"item":{"id":"msg_1","type":"message","status":"in_progress","role":"assistant","content":[]}}

        data: {"type":"response.content_part.added","output_index":0,"item_id":"msg_1","content_index":0,"part":{"type":"output_text","text":"","annotations":[],"logprobs":[]}}

        data: {"type":"response.output_text.delta","output_index":0,"item_id":"msg_1","content_index":0,"delta":"{{{text}}}"}

        data: {"type":"response.output_text.done","output_index":0,"item_id":"msg_1","content_index":0,"text":"{{{text}}}","logprobs":[]}

        data: {"type":"response.output_item.done","output_index":0,"item":{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"{{{text}}}","annotations":[],"logprobs":[]}]}}

        data: {"type":"response.completed","response":{"id":"gen-1","object":"response","created_at":1797216165,"status":"completed","model":"openai/gpt-6.3-astra","output":[{"id":"msg_1","type":"message","status":"completed","role":"assistant","content":[{"type":"output_text","text":"{{{text}}}","annotations":[],"logprobs":[]}]}]}}

        data: [DONE]

        """;

    private const string SaidNothing =
        """
        data: {"type":"response.created","response":{"id":"gen-1","object":"response","status":"in_progress","output":[]}}

        data: {"type":"response.completed","response":{"id":"gen-1","object":"response","created_at":1797216165,"status":"completed","model":"openai/gpt-6.3-astra","output":[]}}

        data: [DONE]

        """;

    private static HttpResponseMessage Refused(string message) => new(HttpStatusCode.BadRequest)
    {
        Content = new StringContent($$$"""{"error":{"message":"{{{message}}}","code":400}}""", Encoding.UTF8, "application/json")
    };

    // Each request answered with the next of what it was given: an event stream to say, null for a
    // refusal, a failure to throw. The last one answers any request after it.
    private sealed class Wire(params object?[] answers) : HttpMessageHandler
    {
        public List<JsonObject> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject());
            return answers[Math.Min(Bodies.Count, answers.Length) - 1] switch
            {
                string said => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(said, Encoding.UTF8, "text/event-stream") },
                Func<Exception> failure => throw failure(),
                Func<HttpResponseMessage> answer => answer(),
                _ => Refused("tool_choice none is not taken here")
            };
        }
    }

    // Answers a turn at once and a summary after a silence. Told apart by what is asked and not by their order,
    // so a turn's request that a busy machine was slow over, and that is made again, changes nothing.
    private sealed class SilentOverSummaries(TimeSpan silence) : HttpMessageHandler
    {
        private int _summariesAsked;

        public int SummariesAsked => _summariesAsked;
        public JsonObject? LastTurn { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            var asksSummary = Texts(body)[^1] == CompactionPrompt.Ask;
            if (asksSummary)
            {
                Interlocked.Increment(ref _summariesAsked);
                await Task.Delay(silence, cancellationToken);
            }
            else
            {
                LastTurn = body;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Said(asksSummary ? _summary : "ok"), Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class Kept : IConversationCompactions
    {
        private readonly Dictionary<string, ConversationCompaction> _byHistory = [];

        public Task<ConversationCompaction?> FindAsync(string history, CancellationToken ct) =>
            Task.FromResult(_byHistory.GetValueOrDefault(history));

        public Task KeepAsync(string history, ConversationCompaction compaction, CancellationToken ct)
        {
            _byHistory[history] = compaction;
            return Task.CompletedTask;
        }
    }
}
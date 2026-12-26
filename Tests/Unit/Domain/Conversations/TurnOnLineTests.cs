using Domain.Conversations;
using Domain.DTOs;
using Domain.Extensions;
using Domain.Prompts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// What a turn reads of its conversation's line and what it leaves on it, however it ends:
//   TurnOnLineTests.cs          an answered turn, the names its messages are kept under, a reroll
//   TurnOnLineTests.CutOff.cs   a turn stopped, or out of room
//   TurnOnLineTests.Failed.cs   a turn that failed, and the retry of it
public partial class TurnOnLineTests
{
    private static readonly DateTimeOffset _at = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

    // The line, as each turn finds it and leaves it.
    private readonly List<ChatMessage> _line = [];

    private readonly List<int> _dropped = [];

    [Fact]
    public void AnAnsweredTurn_IsItsRequestAndItsReply_StampedWithWhenAndTheModelItRanOn()
    {
        var asked = Said("Hola");
        asked.SetModel("the/model");

        Take(Answered("answer"), asked);

        _line.Select(m => (m.Role.Value, m.Text, m.GetModel())).ShouldBe(
            [("user", "Hola", "the/model"), ("assistant", "answer", "the/model")]);
        _line[1].GetTimestamp().ShouldBe(_at);
        _line.ShouldAllBe(m => !m.IsInterrupted() && !m.IsFailedTurn());
    }

    // The run writes into the messages it is handed, and hands its reply on to whoever reads it.
    [Fact]
    public void WhatATurnIsHanded_IsLeftAsItWas()
    {
        var asked = Said("Hola");
        var reply = new ChatMessage(ChatRole.Assistant, "answer");

        Take(new TurnEnding.Answered([reply]), asked);

        asked.AdditionalProperties.ShouldBeNull();
        reply.AdditionalProperties.ShouldBeNull();
    }

    // A skill loaded ahead of the answer is the turn's: between the message and its reply, as the model read it.
    [Fact]
    public void WhatTheRunAddedToTheRequest_IsKeptBetweenItAndTheReply()
    {
        Take(Answered("answer"), [Said("Hola")], added: SkillLoad());

        _line.Select(m => (m.Role.Value, m.Text)).ShouldBe(
            [("user", "Hola"), ("assistant", ""), ("tool", ""), ("assistant", "answer")]);
    }

    // Watched as it was thought, and no part of the conversation: the model went on without it.
    [Fact]
    public void AThoughtLostWithItsConnection_IsNotKept()
    {
        var lost = LostThought.EndOf("m-1").Contents;

        Take(new TurnEnding.Answered(
        [
            new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("Half"), .. lost]),
            new ChatMessage(ChatRole.Assistant,
                [new TextContent("Hello"), new TextReasoningContent("Half"), .. lost, new TextReasoningContent("Whole") { ProtectedData = "seal" }])
        ]), Said("Hi"));

        _line.Count.ShouldBe(2);
        _line[1].Contents.OfType<TextReasoningContent>().ShouldHaveSingleItem().ProtectedData.ShouldBe("seal");
        _line[1].Text.ShouldBe("Hello");
    }

    [Fact]
    public void ATurnEndsOnce()
    {
        var turn = new TurnOnLine([], [Said("Hola")]);
        turn.End(Answered("answer"), [], [], _at);

        Should.Throw<InvalidOperationException>(() => turn.End(new TurnEnding.Stopped(), [], [], _at));
    }

    // Every message a turn keeps has a name of its own: how a page names one message to reroll, edit, delete or
    // fork from, since the provider's MessageId is one id per model call and a person's message has none.
    [Fact]
    public void EveryMessageKept_HasANameOfItsOwn_AFailedTurnsToo()
    {
        Take(Answered("answer"), Said("Hola"));
        Take(new TurnEnding.Failed(Refusal), Said("Otra"));

        var names = _line.Select(m => m.GetEntryId()).ToList();
        names.Count.ShouldBe(4);
        names.ShouldAllBe(name => !string.IsNullOrEmpty(name));
        names.ShouldBeUnique();
    }

    [Fact]
    public void AMessageThatAlreadyHasAName_KeepsIt()
    {
        Take(Answered("answer"), Named(ChatRole.User, "Hola", "given"));

        _line[0].GetEntryId().ShouldBe("given");
    }

    // A legacy name is a place and a fingerprint, never a message's own: none is ever kept as one.
    [Fact]
    public void ALegacyName_IsNeverKept()
    {
        Take(Answered("answer"), Named(ChatRole.User, "hola", "legacy:2:abcdef"));

        _line.ShouldAllBe(m => !HistoryEntries.IsLegacy(m.GetEntryId()!));
    }

    // A reroll answers the person's message again, which is already the last thing on the line: the turn carries
    // it under its own name, the model reads it once, and it is not kept twice, so the versions put aside after it
    // stay where it is.
    [Fact]
    public void AReroll_IsReadOnce_AndKeptOnce()
    {
        EndsOnAMessageToReroll();

        var read = Take(Answered("answer"), Named(ChatRole.User, "hola", "u1"));

        read.Select(m => m.Text).ShouldBe(["earlier", "old", "hola"]);
        _line.Select(m => (m.GetEntryId(), m.Text)).ShouldBe(
            [("u0", "earlier"), ("a0", "old"), ("u1", "hola"), (_line[3].GetEntryId(), "answer")]);
    }

    // One that fails leaves the person's message marked as the failed turn it was, in its place and under its
    // name, so a retry replaces it and the versions after it are still found by it.
    [Fact]
    public void AFailedReroll_MarksTheMessageFailedInItsPlace()
    {
        EndsOnAMessageToReroll();

        Take(new TurnEnding.Failed(Refusal), Named(ChatRole.User, "hola", "u1"));

        _line.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("earlier", false), ("old", false), ("hola", true), (Refusal, true)]);
        _line[2].GetEntryId().ShouldBe("u1");

        Take(Answered("answer"), Said("hola"));

        _line.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("earlier", false), ("old", false), ("hola", false), ("answer", false)]);
        _line[2].GetEntryId().ShouldBe("u1");
    }

    [Fact]
    public void AStoppedReroll_LeavesTheMessageAsItWas()
    {
        EndsOnAMessageToReroll();

        Take(new TurnEnding.Stopped(), Named(ChatRole.User, "hola", "u1"));

        _line.Select(m => m.GetEntryId()).ShouldBe(["u0", "a0", "u1"]);
    }

    // Something was said after it between the put-aside and the turn: it is an ordinary turn, its message kept
    // again under a new name rather than a second copy of the old one's.
    [Fact]
    public void ARerollWhoseMessageIsNoLongerLast_IsAnOrdinaryTurn()
    {
        EndsOnAMessageToReroll();
        _line.Add(Named(ChatRole.Assistant, "a fire's answer", "a1"));

        var read = Take(Answered("answer"), Named(ChatRole.User, "hola", "u1"));

        read.Count(m => m.Text == "hola").ShouldBe(2);
        _line.Select(m => m.Text).ShouldBe(["earlier", "old", "hola", "a fire's answer", "hola", "answer"]);
        _line[4].GetEntryId().ShouldNotBe("u1");
    }

    // The message is gone altogether (deleted from another page as this one asked): the turn still answers it.
    [Fact]
    public void ARerollWhoseMessageIsGone_KeepsItAsAnyOther()
    {
        _line.Add(Named(ChatRole.Assistant, "old", "a0"));

        Take(Answered("answer"), Named(ChatRole.User, "hola", "u1"));

        _line.Select(m => (m.GetEntryId(), m.Text)).ShouldBe([("a0", "old"), ("u1", "hola"), (_line[2].GetEntryId(), "answer")]);
        _dropped.ShouldBeEmpty();
    }

    // /compact's summary ends with its own turn, found again by the name the conversation group gave the
    // ask before it was kept: the turn after must read neither the ask nor what the host answered it.
    [Fact]
    public void TheNextTurn_FindsTheTurnASummaryEndedWith_ByTheNameItWasKeptUnder()
    {
        Take(Answered("Once upon a time"), Said("hola"));
        var ask = Named(ChatRole.User, "/compact", "ask-1");
        ask.MarkCompaction();
        Take(Answered("Conversation summarised."), ask);

        var read = Take(Answered("ok"), Said("sigue"));

        CompactedConversation.AsRead(read, ConversationCompaction.OfTurn("ask-1", "what was done")).Select(m => m.Text)
            .ShouldBe(["hola", CompactionPrompt.SummarisedAfterWords("what was done"), "sigue"]);
    }

    // A summary written before a turn's first request ends with the turn before, by the name its message
    // was kept under: every message kept has one, so the next turn finds it.
    [Fact]
    public void TheNextTurn_FindsTheTurnBeforeIt_ByTheNameItsMessageWasKeptUnder()
    {
        Take(Answered("Once upon a time"), Said("hola"));

        var read = Take(Answered("ok"), Said("sigue"));

        var (through, from) = CompactedConversation.BeforeTurn(read).ShouldNotBeNull();
        from.ShouldBe(read.Count - 1);
        CompactedConversation.AsRead(read, ConversationCompaction.OfTurn(through, "what was done")).Select(m => m.Text)
            .ShouldBe(["hola", CompactionPrompt.SummarisedAfterWords("what was done"), "sigue"]);
    }

    private void EndsOnAMessageToReroll() => _line.AddRange(
        [Named(ChatRole.User, "earlier", "u0"), Named(ChatRole.Assistant, "old", "a0"), Named(ChatRole.User, "hola", "u1")]);

    private IReadOnlyList<ChatMessage> Take(TurnEnding ending, ChatMessage asked, params IReadOnlyList<AgentResponseUpdate> streamed) =>
        Take(ending, [asked], streamed: streamed);

    // One turn, as the history store runs it: read, streamed, ended, and what it leaves written to the line.
    // Answers what the model read. `meanwhile` is what became of the line while the turn ran.
    private IReadOnlyList<ChatMessage> Take(
        TurnEnding ending, IReadOnlyList<ChatMessage> asked, IReadOnlyList<ChatMessage>? added = null,
        Action? meanwhile = null, IReadOnlyList<AgentResponseUpdate>? streamed = null)
    {
        var turn = new TurnOnLine([.. _line], asked);
        IReadOnlyList<ChatMessage> read = [.. turn.AsRead(), .. asked, .. added ?? []];
        (streamed ?? []).ToList().ForEach(turn.Stream);
        meanwhile?.Invoke();
        if (turn.End(ending, added ?? [], turn.LastRead is { } last ? [.. _line.Skip(last)] : [], _at) is TurnKept kept)
        {
            if (kept.Drop > 0)
            {
                _dropped.Add(kept.Drop);
                _line.RemoveRange(_line.Count - kept.Drop, kept.Drop);
            }

            _line.AddRange(kept.Append);
        }

        return read;
    }

    private static TurnEnding Answered(string reply) => new TurnEnding.Answered([new ChatMessage(ChatRole.Assistant, reply)]);

    private static ChatMessage Said(string text) => new(ChatRole.User, text);

    private static ChatMessage Named(ChatRole role, string text, string name)
    {
        var message = new ChatMessage(role, text);
        message.SetEntryId(name);
        return message;
    }

    // As the agent streams a round: the model's words and calls under the call's own id, a tool's results under
    // the tool's.
    private static AgentResponseUpdate Streamed(params IReadOnlyList<AIContent> contents) =>
        Streamed("m1", contents);

    private static AgentResponseUpdate Streamed(string id, params IReadOnlyList<AIContent> contents) =>
        new(contents.All(c => c is FunctionResultContent) ? ChatRole.Tool : ChatRole.Assistant, [.. contents]) { MessageId = id };

    // The pair a load leaves, as SkillsProvider hands it.
    private static IReadOnlyList<ChatMessage> SkillLoad() =>
    [
        new(ChatRole.Assistant, [new FunctionCallContent("host-1", "load_skill")]),
        new(ChatRole.Tool, [new FunctionResultContent("host-1", "how to")])
    ];
}
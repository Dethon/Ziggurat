using Domain.Extensions;
using Domain.Prompts;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Prompts;

// A turn asked to be worked persistently reads what that asks of it beside its message: never stored,
// never part of the instructions, gone again when the next turn is asked at a fixed effort.
public class PersistentTurnNoteTests
{
    [Fact]
    public void APersistentTurn_IsSentTheModeRulesAsAUserNoteAheadOfItsMessage()
    {
        var asked = new ChatMessage(ChatRole.User, "make the animation as good as you can");
        IReadOnlyList<ChatMessage> thread = [new(ChatRole.User, "hello"), new(ChatRole.Assistant, "Hello."), asked];

        var sent = PersistentTurnNote.AsSent(thread);

        sent.Count.ShouldBe(4);
        sent[3].ShouldBeSameAs(asked);
        sent[2].Role.ShouldBe(ChatRole.User);
        sent[2].Text.ShouldStartWith(PersistentTurnNote.Lead);
        sent[2].Text.ShouldContain(PersistentPrompt.Instructions);
        sent.Take(2).ShouldBe(thread.Take(2));
    }

    // Every request of the turn's tool loop carries the note where the first did, so what the provider
    // cached of the turn stays cached.
    [Fact]
    public void TheNote_StaysWhereItWas_WhileTheTurnsToolsRun()
    {
        IReadOnlyList<ChatMessage> first = [new(ChatRole.User, "hello"), new(ChatRole.Assistant, "Hello."), new(ChatRole.User, "go on")];
        IReadOnlyList<ChatMessage> later =
        [
            .. first,
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "render")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "rendered")])
        ];

        var sentFirst = PersistentTurnNote.AsSent(first);
        var sentLater = PersistentTurnNote.AsSent(later);

        sentLater.Take(sentFirst.Count).Select(m => m.Text).ShouldBe(sentFirst.Select(m => m.Text));
    }

    // Continue's hidden ask carries on the turn before it, so the note stays ahead of the message that
    // turn began with.
    [Fact]
    public void AContinuedTurn_KeepsTheNoteAheadOfThePersonsOwnMessage()
    {
        var asked = new ChatMessage(ChatRole.User, "keep improving it");
        var carryOn = new ChatMessage(ChatRole.User, "continue");
        carryOn.MarkContinuation();
        IReadOnlyList<ChatMessage> thread = [asked, new(ChatRole.Assistant, "Rendering"), carryOn];

        var sent = PersistentTurnNote.AsSent(thread);

        sent.Count.ShouldBe(4);
        sent[0].Text.ShouldStartWith(PersistentTurnNote.Lead);
        sent[1].ShouldBeSameAs(asked);
    }

    [Fact]
    public void AConversationWithNoPersonsMessage_IsSentAsItIs()
    {
        IReadOnlyList<ChatMessage> thread = [new(ChatRole.Assistant, "Good morning.")];

        PersistentTurnNote.AsSent(thread).ShouldBeSameAs(thread);
    }

    // What the mode asks, held to the words: the rules the turn is to work by, each of which the
    // comparison with Codex's own harness (2026-12-15) found missing here.
    [Fact]
    public void TheRules_SayWhatEndsATurn_AndWhatToAskBeforeEndingOne()
    {
        PersistentPrompt.Instructions.ShouldContain("A reply with no tool call ends your turn");
        PersistentPrompt.Instructions.ShouldContain("keep going");
        PersistentPrompt.Instructions.ShouldContain("starting point");
    }
}
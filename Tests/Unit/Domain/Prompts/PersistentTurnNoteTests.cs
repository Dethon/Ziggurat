using Domain.Extensions;
using Domain.Prompts;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Prompts;

// A conversation worked persistently reads what that asks of it once, where the mode began, and that
// it is over where it ended: never stored, never part of the instructions, and never moved by a later
// message, so nothing a provider cached of the conversation is sent to it again as new.
public class PersistentTurnNoteTests
{
    private readonly HashSet<ChatMessage> _persistent = new(ReferenceEqualityComparer.Instance);

    // A turn's own message, as the agent keeps it: with the model that worked it.
    private static ChatMessage Asked(string text)
    {
        var message = new ChatMessage(ChatRole.User, text);
        message.SetModel("openai/gpt-6.3-astra");
        return message;
    }

    private ChatMessage Persistently(string text)
    {
        var message = Asked(text);
        _persistent.Add(message);
        return message;
    }

    private IReadOnlyList<ChatMessage> Sent(IReadOnlyList<ChatMessage> thread) => PersistentTurnNote.AsSent(thread, _persistent.Contains);

    [Fact]
    public void WhereTheModeBegins_ItsRulesAreSaidAsAUserNoteAheadOfThatMessage()
    {
        var asked = Persistently("make the animation as good as you can");
        IReadOnlyList<ChatMessage> thread = [Asked("hello"), new(ChatRole.Assistant, "Hello."), asked];

        var sent = Sent(thread);

        sent.Count.ShouldBe(4);
        sent[3].ShouldBeSameAs(asked);
        sent[2].Role.ShouldBe(ChatRole.User);
        sent[2].Text.ShouldStartWith(PersistentTurnNote.Lead);
        sent[2].Text.ShouldContain(PersistentPrompt.Instructions);
        sent.Take(2).ShouldBe(thread.Take(2));
    }

    // What Codex's harness does (2026-12-15): said once, and a follow-up or a steer in the mode says
    // nothing more. Ahead of each turn's own message it moved with every one of them, and the turn
    // before was sent again as new.
    [Fact]
    public void ALaterMessageInTheMode_AddsNothing_AndMovesNothing()
    {
        IReadOnlyList<ChatMessage> first =
        [
            Asked("hello"), new(ChatRole.Assistant, "Hello."), Persistently("go on"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "render")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "rendered")]),
            new(ChatRole.Assistant, "Rendered.")
        ];
        IReadOnlyList<ChatMessage> later = [.. first, Persistently("the legs are too short"), new(ChatRole.Assistant, "Longer now.")];

        var sentFirst = Sent(first);
        var sentLater = Sent(later);

        sentLater.Count.ShouldBe(later.Count + 1);
        sentLater.Take(sentFirst.Count).Select(m => m.Text).ShouldBe(sentFirst.Select(m => m.Text));
    }

    [Fact]
    public void WhereTheModeEnds_TheNextMessageIsToldSo_AndThatStaysWhereItWas()
    {
        var fixedEffort = Asked("thanks, what time is it?");
        IReadOnlyList<ChatMessage> thread = [Persistently("go on"), new(ChatRole.Assistant, "Done."), fixedEffort];
        IReadOnlyList<ChatMessage> later = [.. thread, new(ChatRole.Assistant, "Noon."), Asked("and tomorrow's weather?")];

        var sent = Sent(thread);
        var sentLater = Sent(later);

        sent.Count.ShouldBe(5);
        sent[3].Role.ShouldBe(ChatRole.User);
        sent[3].Text.ShouldBe(PersistentTurnNote.Ended);
        sent[4].ShouldBeSameAs(fixedEffort);
        sentLater.Count.ShouldBe(later.Count + 2);
        sentLater.Take(sent.Count).Select(m => m.Text).ShouldBe(sent.Select(m => m.Text));
    }

    [Fact]
    public void TheModeAskedForAgain_IsToldItsRulesAgain()
    {
        IReadOnlyList<ChatMessage> thread =
        [
            Persistently("go on"), new(ChatRole.Assistant, "Done."), Asked("thanks"), new(ChatRole.Assistant, "Welcome."),
            Persistently("now the wings")
        ];

        var sent = Sent(thread);

        sent.Count(m => m.Text.StartsWith(PersistentTurnNote.Lead, StringComparison.Ordinal)).ShouldBe(2);
        sent[^2].Text.ShouldStartWith(PersistentTurnNote.Lead);
    }

    // Steers that went in together are one turn of several messages: the rules stand ahead of the
    // first of them, never between two.
    [Fact]
    public void SteersThatWentInTogether_ReadTheRulesAheadOfTheFirst()
    {
        var first = Persistently("the legs are too short");
        var second = Persistently("and the tail is missing");
        IReadOnlyList<ChatMessage> thread = [Asked("hello"), new(ChatRole.Assistant, "Hello."), first, second];

        var sent = Sent(thread);

        sent.Count.ShouldBe(5);
        sent[2].Text.ShouldStartWith(PersistentTurnNote.Lead);
        sent[3].ShouldBeSameAs(first);
        sent[4].ShouldBeSameAs(second);
    }

    // Continue's hidden ask is asked at an effort of its own, like any message: in the mode it says
    // nothing more, and out of it the mode is over from there.
    [Fact]
    public void AContinuedTurn_IsInTheModeItsOwnAskIsIn()
    {
        var carryOn = Persistently("continue");
        carryOn.MarkContinuation();
        var carryOnOutOfIt = Asked("continue");
        carryOnOutOfIt.MarkContinuation();
        IReadOnlyList<ChatMessage> thread = [Persistently("keep improving it"), new(ChatRole.Assistant, "Rendering"), carryOn];

        Sent(thread).Count.ShouldBe(4);
        Sent([.. thread, new(ChatRole.Assistant, "Rendered"), carryOnOutOfIt])[5].Text.ShouldBe(PersistentTurnNote.Ended);
    }

    // The host answers an ask for the conversation's summary: no turn of the model's, so the mode is
    // neither ended by it nor begun again after it.
    [Fact]
    public void AnAskForTheSummary_NeitherEndsTheModeNorBeginsIt()
    {
        var compact = Asked("/compact");
        compact.MarkCompaction();
        IReadOnlyList<ChatMessage> thread =
        [
            Persistently("go on"), new(ChatRole.Assistant, "Done."), compact, new(ChatRole.Assistant, "Too short to summarise."),
            Persistently("now the wings")
        ];

        var sent = Sent(thread);

        sent.Count.ShouldBe(thread.Count + 1);
        sent[0].Text.ShouldStartWith(PersistentTurnNote.Lead);
    }

    // A note of the host's own is user-role too (a spoken turn's rules, a summary standing for what
    // it covers) and no turn's message: the agent kept no model on it, and the mode is not ended by it.
    [Fact]
    public void ANoteOfTheHosts_InsideTheMode_IsPassedOver()
    {
        IReadOnlyList<ChatMessage> thread =
        [
            Persistently("go on"), new(ChatRole.Assistant, "Done."), new(ChatRole.User, "[By the host: the next message was spoken aloud.]"),
            Persistently("now the wings")
        ];

        Sent(thread).Count.ShouldBe(thread.Count + 1);
    }

    [Fact]
    public void AConversationNeverWorkedPersistently_IsSentAsItIs()
    {
        IReadOnlyList<ChatMessage> thread = [Asked("hello"), new(ChatRole.Assistant, "Good morning.")];

        Sent(thread).ShouldBeSameAs(thread);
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
using System.Text.Json;
using Domain.Extensions;
using Domain.Prompts;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Prompts;

// A turn spoken in WebChat's voice mode is answered aloud, in a conversation whose instructions
// were built for reading. The voice rules reach that one turn as a note beside its message: never
// stored, never part of the instructions, gone again when the next turn is typed.
public class SpokenTurnNoteTests
{
    [Fact]
    public void ASpokenTurn_IsSentTheVoiceRulesAsAUserNoteAheadOfItsMessage()
    {
        var reply = new ChatMessage(ChatRole.Assistant, "Hola.");
        var spoken = Spoken("enciende la luz");
        IReadOnlyList<ChatMessage> thread = [Typed("hola"), reply, spoken];

        var sent = SpokenTurnNote.AsSent(thread, instructions: null);

        sent.Count.ShouldBe(4);
        sent[3].ShouldBeSameAs(spoken);
        sent[2].Role.ShouldBe(ChatRole.User);
        sent[2].Text.ShouldStartWith(SpokenTurnNote.Lead);
        sent[2].Text.ShouldContain(VoicePrompt.Instructions);
        sent.Take(2).ShouldBe(thread.Take(2));
    }

    [Fact]
    public void ATypedTurn_IsSentAsItIs_EvenAfterASpokenOne()
    {
        IReadOnlyList<ChatMessage> thread =
            [Spoken("enciende la luz"), new ChatMessage(ChatRole.Assistant, "Hecho."), Typed("y ahora explícame por qué")];

        SpokenTurnNote.AsSent(thread, instructions: null).ShouldBeSameAs(thread);
    }

    // Every request of the turn's tool loop carries the note where the first did, so what the
    // provider cached of the turn stays cached.
    [Fact]
    public void TheNote_StaysWhereItWas_WhileTheTurnsToolsRun()
    {
        var spoken = Spoken("qué tiempo hace");
        IReadOnlyList<ChatMessage> first = [Typed("hola"), new ChatMessage(ChatRole.Assistant, "Hola."), spoken];
        IReadOnlyList<ChatMessage> later =
        [
            .. first,
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "weather")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "sol")])
        ];

        var sentFirst = SpokenTurnNote.AsSent(first, instructions: null);
        var sentLater = SpokenTurnNote.AsSent(later, instructions: null);

        sentLater.Take(sentFirst.Count).Select(m => m.Text).ShouldBe(sentFirst.Select(m => m.Text));
    }

    // Continue's hidden ask carries on the turn before it: a spoken turn carried on is still spoken.
    [Fact]
    public void AContinuedSpokenTurn_StillReadsTheRules()
    {
        var carryOn = new ChatMessage(ChatRole.User, "continue");
        carryOn.MarkContinuation();
        IReadOnlyList<ChatMessage> thread = [Spoken("cuéntame"), new ChatMessage(ChatRole.Assistant, "Érase"), carryOn];

        SpokenTurnNote.AsSent(thread, instructions: null).Count.ShouldBe(4);
    }

    // An agent a household has answer aloud already reads them in its instructions.
    [Fact]
    public void AnAgentWhoseInstructionsCarryTheRules_IsNotSentThemTwice()
    {
        IReadOnlyList<ChatMessage> thread = [Spoken("enciende la luz")];

        SpokenTurnNote.AsSent(thread, $"You are Nabu.\n\n{VoicePrompt.Instructions}").ShouldBeSameAs(thread);
        IReadOnlyList<ChatMessage> withSystem = [new ChatMessage(ChatRole.System, VoicePrompt.Instructions), .. thread];
        SpokenTurnNote.AsSent(withSystem, instructions: null).ShouldBeSameAs(withSystem);
    }

    [Fact]
    public void ThatATurnWasSpoken_SurvivesTheStore()
    {
        var stored = JsonSerializer.Deserialize<ChatMessage>(
            JsonSerializer.Serialize(Spoken("hola"), AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;

        stored.IsSpoken().ShouldBeTrue();
        Typed("hola").IsSpoken().ShouldBeFalse();
    }

    private static ChatMessage Typed(string text) => new(ChatRole.User, text);

    private static ChatMessage Spoken(string text)
    {
        var message = new ChatMessage(ChatRole.User, text);
        message.MarkSpoken();
        return message;
    }
}
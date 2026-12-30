using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// A turn that fails — the household's key refused, out of credit, the model erroring — is kept in the
// conversation as the person's message and what they were told, so the conversation they come back to
// shows both. The model never reads a failed turn back, and a retry of it takes its place rather than
// standing beside it.
public partial class TurnOnLineTests
{
    private const string Refusal = "OpenRouter refused your household's key, so its assistant could not answer.";

    [Fact]
    public void AFailedTurn_KeepsThePersonsMessage_AndWhatTheyWereTold_BothMarkedFailed()
    {
        Take(Answered("answered"), Said("earlier"));

        Take(new TurnEnding.Failed(Refusal), Said("Hola"));

        _line.Select(m => (m.Role.Value, m.Text, m.IsFailedTurn())).ShouldBe(
        [
            ("user", "earlier", false),
            ("assistant", "answered", false),
            ("user", "Hola", true),
            ("assistant", Refusal, true)
        ]);
    }

    [Fact]
    public void ARetry_KeepsTheNameOfTheMessageItReplaces()
    {
        Take(new TurnEnding.Failed(Refusal), Said("Hola"));
        var failed = _line[0].GetEntryId();

        Take(Answered("answer"), Again("Hola"));

        _line.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe([("Hola", false), ("answer", false)]);
        _line[0].GetEntryId().ShouldBe(failed);
        _line[0].GetRetryOf().ShouldBeNull();
    }

    // A page that never read the failed message back knows it by the id it sent it under.
    [Fact]
    public void ARetry_MayNameTheMessageByTheIdItWasSentUnder()
    {
        var first = Said("Hola");
        first.SetSentAs("c-1");
        Take(new TurnEnding.Failed(Refusal), first);
        var again = Said("Hola");
        again.SetSentAs("c-2");
        again.SetRetryOf("c-1");

        Take(Answered("answer"), again);

        _line.Select(m => m.Text).ShouldBe(["Hola", "answer"]);
    }

    // The same words are no retry: another person's "ok", or the same one's a second time. Nor is a retry of a
    // message the line does not end on any more.
    [Theory]
    [InlineData(null)]
    [InlineData("another")]
    public void WordsThatDoNotNameTheFailedMessage_LeaveItWhereItIs(string? retryOf)
    {
        Take(new TurnEnding.Failed(Refusal), Said("ok"));
        var ok = Said("ok");
        ok.SetRetryOf(retryOf);

        var read = Take(Answered("answer"), ok);

        read.Select(m => m.Text).ShouldBe(["ok"]);
        _line.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("ok", true), (Refusal, true), ("ok", false), ("answer", false)]);
        _line.ShouldAllBe(m => m.GetRetryOf() == null);
    }

    // As a page says it: the words, naming the message that failed last.
    private ChatMessage Again(string words)
    {
        var message = Said(words);
        message.SetRetryOf(_line.Last(m => m.Role == ChatRole.User && m.IsFailedTurn()).GetEntryId());
        return message;
    }

    // Two failed turns one after another are two turns: retrying the second takes its place alone, and the
    // first stays where it is, still failed and never read by the model. Only one turn's own messages (steers
    // that went in together) are retried by its last.
    [Fact]
    public void ARetryOfTheSecondOfTwoFailedTurns_TakesItsPlaceAlone()
    {
        Take(new TurnEnding.Failed(Refusal), Said("Hola"));
        Take(new TurnEnding.Failed(Refusal), Said("Otra cosa"));

        var read = Take(Answered("answer"), Again("Otra cosa"));

        read.Select(m => m.Text).ShouldBe(["Otra cosa"]);
        _dropped.ShouldBe([2]);
        _line.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("Hola", true), (Refusal, true), ("Otra cosa", false), ("answer", false)]);
    }

    // A page retries a failed turn by its last message, so a turn of several is retried by the last of them: its
    // earlier ones are answered too, so the model reads them and they are kept again, ahead of it.
    [Fact]
    public void ARetryOfATurnOfSeveral_ByItsLast_AnswersThemAll()
    {
        Take(new TurnEnding.Failed(Refusal), [Said("in blue"), Said("and in red")]);
        var names = _line.Take(2).Select(m => m.GetEntryId()).ToList();

        var read = Take(Answered("Both it is."), Again("and in red"));

        read.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe([("in blue", false), ("and in red", false)]);
        _line.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("in blue", false), ("and in red", false), ("Both it is.", false)]);
        _line.Take(2).Select(m => m.GetEntryId()).ShouldBe(names);
    }

    // The agent framework marks what it is handed as history. What is kept again is not what it was handed.
    [Fact]
    public void TheEarlierWordsOfARetriedTurn_AreHandedOutAsCopies()
    {
        Take(new TurnEnding.Failed(Refusal), [Said("in blue"), Said("and in red")]);
        var turn = new TurnOnLine([.. _line], [Again("and in red")]);

        turn.AsRead()[0].AdditionalProperties!["_attribution"] = "history";

        turn.End(Answered("Both it is."), [], [_line[^1]], _at).ShouldBeOfType<TurnKept>()
            .Append[0].AdditionalProperties!.Keys.ShouldNotContain("_attribution");
    }

    // Its own tools look back into the conversation as it runs, where the words it answers again are there once.
    [Fact]
    public void TheLineWithARetryOnIt_HoldsTheWordsItAnswersAgainOnce()
    {
        Take(Answered("Hi."), Said("Hola"));
        Take(new TurnEnding.Failed(Refusal), [Said("in blue"), Said("and in red")]);

        new TurnOnLine([.. _line], [Again("and in red")]).AsReadSoFar().Select(m => m.Text)
            .ShouldBe(["Hola", "Hi.", "in blue", "and in red"]);
    }

    // A turn that fails after it already said or did something keeps that as a stopped turn does: as said,
    // read by the model, marked where it was cut off. Only what the person was told of the failure is failed.
    [Fact]
    public void AFailureAfterWords_KeepsTheWords_MarkedInterrupted_AndTheErrorAfterThem()
    {
        FailsAfterItsWords();

        _line.Select(m => (m.Role.Value, m.Text, m.IsInterrupted(), m.IsFailedTurn())).ShouldBe(
        [
            ("user", "Hola", false, false),
            ("assistant", "Once upon ", true, false),
            ("assistant", Refusal, false, true)
        ]);
        Continuation.CanCarryOn(_line).ShouldBeTrue();
        Take(Answered("ok"), Said("sigue")).Select(m => m.Text).ShouldBe(["Hola", "Once upon ", "sigue"]);
    }

    [Fact]
    public void AFailureAfterAToolRan_KeepsTheCallWithItsResult()
    {
        Take(
            new TurnEnding.Failed(Refusal), Said("Hola"),
            Streamed("m1", new FunctionCallContent("c1", "lookup")), Streamed("t1", new FunctionResultContent("c1", "found")));

        _line.Select(m => (m.Role.Value, m.IsInterrupted(), m.IsFailedTurn())).ShouldBe(
            [("user", false, false), ("assistant", false, false), ("tool", true, false), ("assistant", false, true)]);
        Continuation.CanCarryOn(_line).ShouldBeTrue();
    }

    // A call with no answer is no conversation a model can continue: with nothing else said, the turn failed
    // whole, as one that failed before a word.
    [Fact]
    public void AFailureAfterACallWithNoAnswer_IsAFailedTurn()
    {
        Take(new TurnEnding.Failed(Refusal), Said("Hola"), Streamed(new FunctionCallContent("c1", "lookup")));

        _line.Select(m => (m.Role.Value, m.IsFailedTurn())).ShouldBe([("user", true), ("assistant", true)]);
    }

    // An error the turn went on past is kept beside the result it came after, never as a message of its own:
    // that would be a message of the reply its reader is shown nowhere, on which a stopped turn would end.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnErrorTheTurnWentOnPast_IsKeptOnTheResultItCameAfter(bool stoppedRightAfter)
    {
        AIContent call = new FunctionCallContent("c1", "lookup");
        AIContent result = new FunctionResultContent("c1", "found");
        AIContent error = TemporaryError.After("c1", new ErrorContent("overloaded"));

        Take(
            stoppedRightAfter
                ? new TurnEnding.Stopped()
                : new TurnEnding.Answered(
                [
                    new(ChatRole.Assistant, [call]), new(ChatRole.Tool, [result]), new(ChatRole.Assistant, [error]),
                    new(ChatRole.Assistant, "Found it.")
                ]),
            Said("Hola"),
            Streamed("m1", call), Streamed("t1", result), Streamed("m2", error));

        _line.Select(m => m.Role.Value).ShouldBe(stoppedRightAfter ? ["user", "assistant", "tool"] : ["user", "assistant", "tool", "assistant"]);
        _line[2].Contents.OfType<ErrorContent>().ShouldHaveSingleItem().Message.ShouldBe("overloaded");
        _line.ShouldAllBe(m => !m.IsFailedTurn());
        _line[^1].IsInterrupted().ShouldBe(stoppedRightAfter);
        Continuation.CanCarryOn(_line).ShouldBe(stoppedRightAfter);
    }

    // A turn carried on from a round of tools may meet one before it has a message to keep it on.
    [Fact]
    public void AnErrorBeforeAnythingWasSaid_IsKeptOnWhatWasSaidNext()
    {
        Take(
            new TurnEnding.Answered(
                [new(ChatRole.Assistant, [TemporaryError.After("c0", new ErrorContent("overloaded"))]), new(ChatRole.Assistant, "Hi.")]),
            Said("Hola"));

        _line.Select(m => m.Role.Value).ShouldBe(["user", "assistant"]);
        _line[1].Contents.Select(c => c.GetType()).ShouldBe([typeof(ErrorContent), typeof(TextContent)]);
    }

    // The page retries a turn that failed after it said something as a Continue (it ends cut off), which takes the
    // error's place: the conversation reads as one reply carried on, not one with a failure in its middle. With a
    // skill loaded into it too, which is no word of anybody's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AContinueAfterIt_TakesTheErrorsPlace(bool withASkill)
    {
        FailsAfterItsWords();
        var ask = Said(Continuation.Instruction);
        ask.MarkContinuation();

        Take(Answered("answer"), [ask], added: withASkill ? SkillLoad() : []);

        _dropped.ShouldBe([1]);
        _line.Where(m => m.Text.Length > 0).Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("Hola", false), ("Once upon ", false), (Continuation.Instruction, false), ("answer", false)]);
    }

    // Anything else sent after it leaves the error where it is, as after any failed turn.
    [Fact]
    public void AnotherMessageAfterIt_LeavesTheErrorWhereItIs()
    {
        FailsAfterItsWords();

        Take(Answered("answer"), Said("otra cosa"));

        _dropped.ShouldBeEmpty();
        _line.Select(m => m.Text).ShouldBe(["Hola", "Once upon ", Refusal, "otra cosa", "answer"]);
    }

    // A skill loaded ahead of the answer stands between the words and the error: it is the failed turn's, and
    // goes with it, or the retry stood beside the turn it retried and the conversation said the words twice.
    [Fact]
    public void ARetryOfATurnASkillWasLoadedInto_TakesTheWholeTurnsPlace()
    {
        Take(new TurnEnding.Failed(Refusal), [Said("Hola")], added: SkillLoad());

        Take(Answered("answer"), [Again("Hola")], added: SkillLoad());

        _dropped.ShouldBe([4]);
        _line.Select(m => (m.Role.Value, m.Text, m.IsFailedTurn())).ShouldBe(
            [("user", "Hola", false), ("assistant", "", false), ("tool", "", false), ("assistant", "answer", false)]);
    }

    // Another writer added to the line as the retry ran (a schedule's group delivering into the conversation): what
    // it takes off the line's end would be that writer's. So the failed turn stays where it is, hidden from the
    // model, and the retry goes after, under names of its own.
    [Fact]
    public void ARetryWhoseLineAnotherAddedToMeanwhile_TakesNothingOffIt()
    {
        Take(new TurnEnding.Failed(Refusal), [Said("in blue"), Said("and in red")]);

        Take(Answered("Both it is."), [Again("and in red")], meanwhile: AnotherAdds);

        _dropped.ShouldBeEmpty();
        _line.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
        [
            ("in blue", true), ("and in red", true), (Refusal, true), ("the oven is on", false),
            ("in blue", false), ("and in red", false), ("Both it is.", false)
        ]);
        _line.Select(m => m.GetEntryId()).ShouldBeUnique();
    }

    // The same of a reroll that failed, whose message is on the line behind what was added.
    [Fact]
    public void AFailedRerollWhoseLineAnotherAddedToMeanwhile_TakesNothingOffIt()
    {
        EndsOnAMessageToReroll();

        Take(new TurnEnding.Failed(Refusal), [Named(ChatRole.User, "hola", "u1")], meanwhile: AnotherAdds);

        _dropped.ShouldBeEmpty();
        _line.Skip(2).Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("hola", false), ("the oven is on", false), ("hola", true), (Refusal, true)]);
        _line.Select(m => m.GetEntryId()).ShouldBeUnique();
    }

    private void AnotherAdds() => _line.Add(Named(ChatRole.Assistant, "the oven is on", "f1"));

    private void FailsAfterItsWords() =>
        Take(new TurnEnding.Failed(Refusal), Said("Hola"), Streamed(new TextContent("Once upon ")));
}
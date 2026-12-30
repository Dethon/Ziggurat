using Domain.Agents;
using Domain.Conversations;
using Domain.Exceptions;
using Domain.Extensions;
using Infrastructure.StateManagers;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Integration.StateManagers;

// An agent whose process died in the middle of a turn wrote nothing of it on the line: on prod three people's messages
// and forty minutes of work went with one crash (2026-12-29). The next agent keeps the turn from its journal.
public partial class TurnsKeptInRedisTests
{
    // Made anew each time: the framework marks the call it ran.
    private static IReadOnlyList<AIContent> ACall =>
        [new TextReasoningContent("hm"), new TextContent("Let me look."), new FunctionCallContent("c1", "lookup")];

    [Fact]
    public async Task ATurnItsAgentDiedIn_IsKeptWithWhatItsToolsDid_AsOneThatFailedThereIs()
    {
        await DieInAsync(new Model(ACall), "Hola", atRequest: 2);

        await NextAgentStartsAsync();

        var line = await LineAsync();
        line.Select(m => (m.Role.Value, m.Text, m.IsFailedTurn())).ShouldBe(
        [
            ("user", "Hola", false),
            ("assistant", "Let me look.", false),
            ("tool", "", false),
            ("assistant", TurnFailure.AgentRestarted, true)
        ]);
        line[1].Contents.OfType<FunctionCallContent>().ShouldHaveSingleItem().CallId.ShouldBe("c1");
        line[1].Contents.OfType<TextReasoningContent>().ShouldHaveSingleItem().Text.ShouldBe("hm");
        line[2].Contents.OfType<FunctionResultContent>().ShouldHaveSingleItem().CallId.ShouldBe("c1");
        line.ShouldAllBe(m => m.GetModel() == "the/model");
        Continuation.CanCarryOn(line).ShouldBeTrue();
        (await Db.KeyExistsAsync(RedisThreadStateStore.TurnInFlightKey(Key))).ShouldBeFalse();
        (await Db.KeyExistsAsync(RedisThreadStateStore.JournalKey(Key))).ShouldBeFalse();
    }

    [Fact]
    public async Task ATurnItsAgentDiedInBeforeItDidAnything_IsKeptAsAFailedOne_ToRetry()
    {
        await RunAsync(new Model([new TextContent("Hi.")]), "Hola");
        await DieInAsync(new Model(), "Otra", atRequest: 1);

        await NextAgentStartsAsync();

        (await LineAsync()).Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("Hola", false), ("Hi.", false), ("Otra", true), (TurnFailure.AgentRestarted, true)]);
    }

    // Their page showed them, and offers to go on from them.
    [Fact]
    public async Task WordsItsAgentDiedSaying_AreKeptAsOneThatFailedThereKeepsThem()
    {
        await DieInAsync(new Model([new TextContent("Once upon ")]), "Hola", atRequest: 1, onceSaid: true);

        await NextAgentStartsAsync();

        var line = await LineAsync();
        line.Select(m => (m.Text, m.IsFailedTurn())).ShouldBe(
            [("Hola", false), ("Once upon ", false), (TurnFailure.AgentRestarted, true)]);
        Continuation.CanCarryOn(line).ShouldBeTrue();
    }

    [Fact]
    public async Task ARetryItsAgentDiedIn_TakesThePlaceOfWhatItRetried_UnderItsName()
    {
        await NewStore().AppendMessagesAsync(Key,
            [Failed(ChatRole.User, "Hola", "u1"), Failed(ChatRole.Assistant, "An error occurred: down", "e1")]);
        await DieInAsync(new Model(ACall), "Hola", atRequest: 2, retryOf: "u1");

        await NextAgentStartsAsync();

        var line = await LineAsync();
        line.Select(m => m.Text).ShouldBe(["Hola", "Let me look.", "", TurnFailure.AgentRestarted]);
        line[0].GetEntryId().ShouldBe("u1");
    }

    [Fact]
    public async Task ASkillLoadedAheadOfTheAnswer_IsKeptWithTheTurn()
    {
        await DieInAsync(new Model(ACall), "Hola", atRequest: 2, beside: new PreloadedSkill());

        await NextAgentStartsAsync();

        (await LineAsync()).SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.CallId).ShouldBe(["host-1", "c1"]);
    }

    [Fact]
    public async Task ATurnThatEnded_LeavesTheNextAgentNothing()
    {
        await RunAsync(new Model(ACall, [new TextContent("Found it.")]), "Hola");
        var kept = await LineAsync();

        await NextAgentStartsAsync();

        (await LineAsync()).Count.ShouldBe(kept.Count);
        (await NewStore().LeftAsync()).ShouldNotContain(left => left.Key == Key);
    }

    // It died after the turn was on the line and before the journal went.
    [Theory]
    [InlineData(null)]
    [InlineData("u1")]
    public async Task ATurnKeptAlready_IsNotKeptTwice(string? retryOf)
    {
        if (retryOf is not null)
        {
            await NewStore().AppendMessagesAsync(Key,
                [Failed(ChatRole.User, "Hola", retryOf), Failed(ChatRole.Assistant, "An error occurred: down", "e1")]);
        }

        var asked = new ChatMessage(ChatRole.User, "Hola");
        asked.SetRetryOf(retryOf);
        var turn = new TurnOnLine(await LineAsync(), [asked]);
        await NewStore().BeginAsync(Key, turn);
        await NewStore().KeepTurnAsync(
            Key, turn, new TurnEnding.Answered([new ChatMessage(ChatRole.Assistant, "Hi.")]), [], DateTimeOffset.UtcNow);

        await NextAgentStartsAsync();

        (await LineAsync()).Select(m => m.Text).ShouldBe(["Hola", "Hi."]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConversationClearedOrDeletedWhileItsAgentDied_IsNotBroughtBack(bool deleted)
    {
        await RunAsync(new Model([new TextContent("Hi.")]), "Hola");
        await DieInAsync(new Model(ACall), "Otra", atRequest: 2);
        await (deleted ? NewStore().DeleteAsync(_conversation) : NewStore().ClearAsync(_conversation));

        await NextAgentStartsAsync();

        (await LineAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorkersRun_IsNotJournaled()
    {
        var run = new WorkerRunKey(_conversation, WorkerRunKey.NewRunId()).ToString();

        await NewStore().BeginAsync(run, new TurnOnLine([], [new ChatMessage(ChatRole.User, "dig")]));

        (await NewStore().LeftAsync()).ShouldNotContain(left => left.Key == run);
    }

    // Runs the turn until its model is asked for the given time, or has said what it then does, and never lets it go on:
    // nothing after that is written.
    private async Task DieInAsync(
        Model model, string text, int atRequest, string? retryOf = null, bool onceSaid = false, params AIContextProvider[] beside)
    {
        var died = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> die = async () =>
        {
            if (model.Asked.Count == atRequest)
            {
                died.TrySetResult();
                await Task.Delay(Timeout.Infinite, CancellationToken.None);
            }
        };
        (model.WhenAsked, model.WhenSaid) = onceSaid ? (model.WhenAsked, die) : (die, model.WhenSaid);
        _ = RunAsync(model, text, stopping: null, retryOf, beside);
        await died.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private Task NextAgentStartsAsync() =>
        new LostTurns(NewStore(), NewStore(), TimeProvider.System, NullLogger<LostTurns>.Instance).KeepAsync();
}
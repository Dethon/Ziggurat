using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

public sealed partial class ChatHubQueueTests
{
    // The agent ends the second key after the one answer; that end draws nothing on the page.
    [Fact]
    public async Task SteersWaitingWhenTheRunningTurnEnds_AreAllDrawnThere_AndAnsweredAsOneTurn()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var first = TurnKeyOf("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer one", "c-3", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer two", "c-4", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer one"));
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer two"));
        await AgentWasSentAsync("steer two");
        var (one, two) = (TurnKeyOf("steer one"), TurnKeyOf("steer two"));

        await StreamAsync("cut short", first);
        var receipt = await EndTurnThroughTheToolAsync(first);

        receipt.SteeredTogether.ShouldBe([one, two]);
        await Eventually.Until(() => wire.Said().Contains("user: steer two"), "both steers are drawn at the cut");
        wire.Said().ShouldBe(["user: first", "agent: cut short", "user: steer one", "user: steer two"]);
        var queue = await fran.GetQueue(TopicId);
        queue.Steering.ShouldBeEmpty();
        queue.Items.Select(i => i.Content).ShouldBe(["older"]);
        queue.RunningFor.ShouldBe("fran");

        await StreamAsync("both answered", one);
        await FinishTurnAsync(" at once", one);
        await Eventually.Settle();
        (await SentSoFarAsync()).ShouldBe(["first", "steer one", "steer two"]);
        _streamService.IsStreaming(TopicId).ShouldBeTrue();

        await EndRefusedTurnAsync(two);
        await AgentWasSentAsync("older");
        await FinishTurnAsync("answer to older");
        await wire.Ended;
        var chunks = wire.Chunks();
        var answered = chunks.ToList().FindIndex(c => c.Content == " at once");
        var older = chunks.ToList().FindIndex(c => c.UserMessage is not null && c.Content == "older");
        chunks.Skip(answered).Take(older - answered).Count(c => c.IsComplete).ShouldBe(1);
        wire.Said().ShouldBe([
            "user: first", "agent: cut short",
            "user: steer one", "user: steer two", "agent: both answered", "agent:  at once",
            "user: older", "agent: answer to older"
        ]);
    }

    [Fact]
    public async Task SteersDrawnTogetherWhoseTurnFailsToSetUp_AreAnsweredOnce_AndTheQueueGoesOn()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var first = TurnKeyOf("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer one", "c-3", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer two", "c-4", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer one"));
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer two"));
        await AgentWasSentAsync("steer two");
        var (one, two) = (TurnKeyOf("steer one"), TurnKeyOf("steer two"));
        await StreamAsync("cut short", first);
        (await EndTurnThroughTheToolAsync(first)).SteeredTogether.ShouldBe([one, two]);

        await RefuseTurnAsync("could not get ready", one);
        await Eventually.Settle();
        (await SentSoFarAsync()).ShouldBe(["first", "steer one", "steer two"]);
        await EndRefusedTurnAsync(two);
        await AgentWasSentAsync("older");
        await FinishTurnAsync("answer to older");
        await wire.Ended;

        wire.Said().ShouldBe([
            "user: first", "agent: cut short",
            "user: steer one", "user: steer two", "error: could not get ready",
            "user: older", "agent: answer to older"
        ]);
        var chunks = wire.Chunks().ToList();
        var failed = chunks.FindIndex(c => c.Error == "could not get ready");
        var older = chunks.FindIndex(c => c.UserMessage is not null && c.Content == "older");
        // The error and the first key's end, as any refused turn is drawn; the second key's end draws nothing.
        chunks.Skip(failed).Take(older - failed).Count(c => c.IsComplete).ShouldBe(2);
    }

    [Fact]
    public async Task ARefusedSteerAmongThoseWaiting_IsDrawnWithItsRefusal_AndTheOthersGoInTogether()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var first = TurnKeyOf("first");
        (await fran.EnqueueMessage(TopicId, "steer one", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer two", "c-3", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer three", "c-4", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "older", "c-5", null)).ShouldBeTrue();
        foreach (var steer in new[] { "steer one", "steer two", "steer three" })
        {
            await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), steer));
        }

        await AgentWasSentAsync("steer three");
        var (one, two, three) = (TurnKeyOf("steer one"), TurnKeyOf("steer two"), TurnKeyOf("steer three"));
        await RefuseTurnAsync("you were disabled", two);

        (await EndTurnThroughTheToolAsync(first)).SteeredTogether.ShouldBe([one, three]);
        await FinishTurnAsync("one and three", one);
        await EndRefusedTurnAsync(three);
        await AgentWasSentAsync("older");
        await FinishTurnAsync("answer to older");
        await wire.Ended;
        wire.Said().ShouldBe([
            "user: first",
            "user: steer one", "user: steer two", "error: you were disabled", "user: steer three",
            "agent: one and three",
            "user: older", "agent: answer to older"
        ]);
    }

    // The agent waits for every steer drawn with others before their turn begins, so it says the
    // refusal first.
    [Fact]
    public async Task ASteerRefusedAfterTheEndDrewItTogether_IsDrawnUnderTheSteers_BeforeTheirAnswer()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var first = TurnKeyOf("first");
        (await fran.EnqueueMessage(TopicId, "steer one", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer two", "c-3", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "older", "c-4", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer one"));
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer two"));
        await AgentWasSentAsync("steer two");
        var (one, two) = (TurnKeyOf("steer one"), TurnKeyOf("steer two"));

        (await EndTurnThroughTheToolAsync(first)).SteeredTogether.ShouldBe([one, two]);
        await RefuseTurnAsync("you were disabled", two);
        await StreamAsync("one alone", one);
        await FinishTurnAsync(" then", one);
        await AgentWasSentAsync("older");
        await FinishTurnAsync("answer to older");
        await wire.Ended;

        wire.Said().ShouldBe([
            "user: first",
            "user: steer one", "user: steer two", "error: you were disabled",
            "agent: one alone", "agent:  then",
            "user: older", "agent: answer to older"
        ]);
    }

    // The refusal ends the steer's turn, not the running one.
    [Fact]
    public async Task ASteerTheAgentRefusesAsItArrives_LeavesTheRunningReplyStreaming_AndIsAnsweredAfterIt()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer me", "c-3", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        await AgentWasSentAsync("steer me");

        await RefuseTurnAsync("you were disabled", TurnKeyOf("steer me"));
        await StreamAsync("still going");
        await Eventually.Until(() => wire.Said().Contains("agent: still going"), "the running reply goes on");
        await Eventually.Settle();

        wire.Said().ShouldBe(["user: first", "agent: still going"]);
        _streamService.IsStreaming(TopicId).ShouldBeTrue();
        (await SentSoFarAsync()).ShouldBe(["first", "steer me"]);

        await FinishTurnAsync("done");
        await AgentWasSentAsync("older");
        await FinishTurnAsync("answer to older");
        await wire.Ended;
        wire.Said().ShouldBe([
            "user: first", "agent: still going", "agent: done",
            "user: steer me", "error: you were disabled",
            "user: older", "agent: answer to older"
        ]);
    }

    // The refusal's error and its stream's end are two replies, and the running turn can end between them.
    [Fact]
    public async Task ASteersRefusalSplitByTheRunningTurnsEnd_EndsTheSteersTurnOnce_AndRunsOneQueuedMessage()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "third", "c-3", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer me", "c-4", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        await AgentWasSentAsync("steer me");

        await RefuseWithErrorAsync("you were disabled", TurnKeyOf("steer me"));
        await FinishTurnAsync("done");
        await Eventually.Until(() => wire.Said().Contains("error: you were disabled"), "the steer is drawn with its error");
        await Eventually.Settle();
        (await SentSoFarAsync()).ShouldBe(["first", "steer me"]);

        await EndRefusedTurnAsync(TurnKeyOf("steer me"));
        await AgentWasSentAsync("second");
        await Eventually.Settle();
        (await SentSoFarAsync()).ShouldBe(["first", "steer me", "second"]);

        await FinishTurnAsync("answer two");
        await AgentWasSentAsync("third");
        await FinishTurnAsync("answer three");
        await wire.Ended;
        wire.Said().ShouldBe([
            "user: first", "agent: done",
            "user: steer me", "error: you were disabled",
            "user: second", "agent: answer two",
            "user: third", "agent: answer three"
        ]);
    }

    [Fact]
    public async Task TheRunningTurnFailingWithASteerWaiting_SplitsThere_AndTheSteerRuns()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "steer me", "c-2", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        await AgentWasSentAsync("steer me");

        await RefuseTurnAsync("the model failed");
        await Eventually.Until(() => wire.Said().Contains("user: steer me"), "the steer is written once the turn ends");
        _streamService.IsStreaming(TopicId).ShouldBeTrue();
        await StreamAsync("answer to the steer, ", TurnKeyOf("steer me"));
        await FinishTurnAsync("done");

        await wire.Ended;
        wire.Said().ShouldBe([
            "user: first", "error: the model failed",
            "user: steer me", "agent: answer to the steer, ", "agent: done"
        ]);
    }
}
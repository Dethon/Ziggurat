using Domain.DTOs.Channel;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

public sealed partial class ChatHubQueueTests
{
    // Stopped after the end drew them, the steers are the turn the stop cancels, which the agent keeps
    // as stopped.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStop_ReturnsEverySteerWaiting_OrNoneOnceTheyWentInTogether(bool afterTheyWentIn)
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var first = TurnKeyOf("first");
        (await fran.EnqueueMessage(TopicId, "steer one", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer two", "c-3", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer one"));
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer two"));
        await AgentWasSentAsync("steer two");
        var steers = new[] { TurnKeyOf("steer one"), TurnKeyOf("steer two") };

        var atTheCut = afterTheyWentIn ? await EndTurnThroughTheToolAsync(first) : null;
        if (afterTheyWentIn)
        {
            // Read off the wire before the stop ends it, so what the page was shown is all there.
            await Eventually.Until(() => wire.Said().Contains("user: steer two"), "both steers are drawn at the cut");
        }

        await fran.CancelTopic(TopicId);
        await wire.Ended;
        var heardAfter = afterTheyWentIn ? null : await EndTurnThroughTheToolAsync(first);
        await DrainInboxAsync();

        ChannelCancelNotification cancel;
        lock (_receivedLock)
        {
            cancel = _cancels.ShouldHaveSingleItem();
        }

        var taken = await fran.TakeReturned(TopicId);
        if (afterTheyWentIn)
        {
            atTheCut!.SteeredTogether.ShouldBe(steers);
            // Named, though empty: the agent keeps a steer a stop's cancel does not name only when the cancel
            // names what it returned at all.
            cancel.ReturnedTurnKeys.ShouldNotBeNull().ShouldBeEmpty();
            taken.ShouldBeEmpty();
            wire.Said().ShouldBe(["user: first", "user: steer one", "user: steer two"]);
        }
        else
        {
            heardAfter!.SteeredTogether.ShouldBeNull();
            heardAfter.ReturnedTurnKeys.ShouldBe(steers);
            cancel.ReturnedTurnKeys.ShouldBe(steers);
            taken.Select(m => m.Content).ShouldBe(["steer one", "steer two"]);
            wire.Said().ShouldBe(["user: first"]);
        }
    }

    // The agent drops a sent steer not yet started in the cancel's teardown.
    [Fact]
    public async Task AStopWithASteerPending_ReturnsTheSteerToItsSender_AheadOfTheRest()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer me", "c-3", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        await AgentWasSentAsync("steer me");

        await fran.CancelTopic(TopicId);
        await wire.Ended;
        await FinishTurnAsync("answer one, too late");
        await Eventually.Settle();

        (await ArrivedSoFarAsync()).ShouldBe(["first", "steer me", "cancel"]);
        wire.Said().ShouldBe(["user: first"]);
        (await fran.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["steer me", "older"]);
    }

    [Fact]
    public async Task AStopsCancel_NamesTheTurnKeysItHandedBack_TheSteersAmongThem()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer me", "c-3", null)).ShouldBeTrue();
        var older = IdOf(await fran.GetQueue(TopicId), "older");
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        await AgentWasSentAsync("steer me");

        await fran.CancelTopic(TopicId);
        await wire.Ended;
        await DrainInboxAsync();

        ChannelCancelNotification cancel;
        lock (_receivedLock)
        {
            cancel = _cancels.ShouldHaveSingleItem();
        }

        cancel.ReturnedTurnKeys.ShouldBe([TurnKeyOf("steer me"), older]);
    }

    [Fact]
    public async Task ATurnsEndHeardAfterAStop_IsAnsweredWithTheTurnKeysTheStopHandedBack()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "steer me", "c-2", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        await AgentWasSentAsync("steer me");
        var steer = TurnKeyOf("steer me");
        ReplyReceipt.Parse(await SendReplyAsync("still going", isComplete: false)).ReturnedTurnKeys.ShouldBeEmpty();

        await fran.CancelTopic(TopicId);
        await wire.Ended;

        ReplyReceipt.Parse(await SendReplyAsync("", isComplete: true)).ReturnedTurnKeys.ShouldBe([steer]);
    }

    [Fact]
    public async Task AStopWithARefusedSteerHeld_ReturnsTheSteerToItsSender_ItsRefusalNeverDrawn()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer me", "c-3", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        await AgentWasSentAsync("steer me");
        await RefuseTurnAsync("you were disabled", TurnKeyOf("steer me"));

        await fran.CancelTopic(TopicId);
        await wire.Ended;

        wire.Said().ShouldBe(["user: first"]);
        (await fran.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["steer me", "older"]);
    }
}
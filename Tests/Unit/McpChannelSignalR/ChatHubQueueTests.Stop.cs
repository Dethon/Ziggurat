using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

public sealed partial class ChatHubQueueTests
{
    [Fact]
    public async Task Stopping_HoldsEachSendersQueuedMessagesForThem_InQueueOrder_AndRunsNothingFurther()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "marta one", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "fran one", "c-3", null, [_photo])).ShouldBeTrue();
        (await marta.EnqueueMessage(TopicId, "marta two", "c-4", null)).ShouldBeTrue();

        await fran.CancelTopic(TopicId);
        await wire.Ended;
        await FinishTurnAsync("answer one, too late");
        await Eventually.Settle();

        Sent().ShouldBe(["first"]);
        (await fran.GetQueue(TopicId)).Items.ShouldBeEmpty();
        var frans = await fran.TakeReturned(TopicId);
        frans.Select(m => m.Content).ShouldBe(["fran one"]);
        frans[0].Attachments.ShouldBe([_photo]);
        (await marta.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["marta one", "marta two"]);
    }

    // A retry that waited says the failed message again from the composer too.
    [Fact]
    public async Task ARetryHandedBack_StillNamesTheMessageItSaysAgain()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await SendAsync(fran, new TurnRequest(TopicId, "c-2", "again", RetryOf: "u1"))).Outcome.ShouldBe(SendOutcome.Queued);

        await fran.CancelTopic(TopicId);
        await wire.Ended;

        (await fran.TakeReturned(TopicId)).Select(m => m.RetryOf).ShouldBe(["u1"]);
    }

    [Fact]
    public async Task EachSenderIsToldTheirMessagesWait_AndATakeHandsThemOverOnce_WhicheverDeviceAsks()
    {
        var told = TellsOfReturns();
        var fran = HubFor(new SignedInCaller());
        var franOnThePhone = HubFor(CallerAs("fran", "session-phone"));
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await franOnThePhone.EnqueueMessage(TopicId, "fran one", "c-2", null)).ShouldBeTrue();
        (await marta.EnqueueMessage(TopicId, "marta one", "c-3", null)).ShouldBeTrue();

        await marta.CancelTopic(TopicId);
        await wire.Ended;

        Snapshot(told).Select(Told).Order().ShouldBe(["account:fran topic-1 default c-2", "account:marta topic-1 default c-3"]);
        var taken = await Task.WhenAll(fran.TakeReturned(TopicId), franOnThePhone.TakeReturned(TopicId));
        taken.SelectMany(t => t).Select(m => m.Content).ShouldBe(["fran one"]);
        (await fran.TakeReturned(TopicId)).ShouldBeEmpty();
        (await marta.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["marta one"]);
        (await marta.TakeReturned(TopicId)).ShouldBeEmpty();
    }

    // Made private after the stop.
    [Fact]
    public async Task TakingReturnedMessagesOnATopicTheCallerMayNoLongerSee_IsAnsweredAsForNoSuchConversation()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "marta one", "c-2", null)).ShouldBeTrue();
        await fran.CancelTopic(TopicId);
        await wire.Ended;

        GivenTheTopic(owner: "fran", shared: false);
        var refused = await Should.ThrowAsync<HubException>(() => marta.TakeReturned(TopicId));

        refused.Message.ShouldBe(TopicRefusals.NoSuchConversation);
        GivenTheTopic(owner: "fran", shared: true);
        (await marta.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["marta one"]);
    }

    // An installed page from before never takes what a stop returns.
    [Fact]
    public async Task AStopFromAPageThatIgnoresReturns_StillStops_EvenWhenItsPushesFail()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        _sender.Setup(s => s.SendToGroupAsync(
                It.IsAny<string>(), It.IsIn("OnQueueChanged", "OnQueueReturned"), It.IsAny<object>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("the backplane is down"));

        await fran.CancelTopic(TopicId);
        await wire.Ended;
        await FinishTurnAsync("answer one, too late");

        var next = Read(fran.SendMessage(TopicId, "next", "c-3", null, null, CancellationToken.None));
        await AgentWasSentAsync("next");
        await FinishTurnAsync("answer next");
        await next.Ended;
        next.Said().ShouldBe(["user: next", "agent: answer next"]);
        Sent().ShouldBe(["first", "next"]);
    }

    // Taken by the ending turn but not yet written on the stream, a message has not started.
    [Fact]
    public async Task AStopBeforeTheNextMessagesTurnStarts_ReturnsItToo_AheadOfTheRest()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "third", "c-3", null)).ShouldBeTrue();
        var dispatching = HoldTheNextQueuePush();

        await FinishTurnAsync("answer one");
        await dispatching.Asked;
        await fran.CancelTopic(TopicId);
        dispatching.Answer();
        await wire.Ended;
        await Eventually.Settle();

        Sent().ShouldBe(["first"]);
        wire.Said().ShouldBe(["user: first", "agent: answer one"]);
        (await fran.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["second", "third"]);
    }

    [Fact]
    public async Task AStopWhileTheNextMessageIsBeingVouchedFor_ReturnsIt_NeitherDrawnNorSent()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        var vouching = _accounts.HoldNext();

        await FinishTurnAsync("answer one");
        await vouching.Asked;
        await fran.CancelTopic(TopicId);
        vouching.Answer();
        await wire.Ended;
        await Eventually.Settle();

        (await SentSoFarAsync()).ShouldBe(["first"]);
        wire.Said().ShouldBe(["user: first", "agent: answer one"]);
        (await fran.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["second"]);
    }

    // A reroll's message is on the line already, so nothing goes back.
    [Theory]
    [InlineData(false, new[] { "first" })]
    [InlineData(true, new string[0])]
    public async Task AStopWhileTheSendThatOpenedTheStreamIsBeingVouchedFor_SendsNothing_AndReturnsAPersonsMessage(
        bool reroll, string[] returned)
    {
        var told = TellsOfReturns();
        var fran = HubFor(new SignedInCaller());
        var vouching = _accounts.HoldNext();
        var wire = Read(reroll
            ? fran.SendRerun(TopicId, "first", "c-1", null, null, "entry-1", CancellationToken.None)
            : fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await vouching.Asked;

        await fran.CancelTopic(TopicId);
        vouching.Answer();
        await wire.Ended;
        await Eventually.Settle();

        (await ArrivedSoFarAsync()).ShouldBe(["cancel"]);
        wire.Said().ShouldBeEmpty();
        Snapshot(told).Select(Told).ShouldBe(reroll ? [] : ["account:fran topic-1 default c-1"]);
        var taken = await fran.TakeReturned(TopicId);
        taken.Select(m => m.Content).ShouldBe(returned);
        taken.Select(m => m.CorrelationId).ShouldBe(reroll ? [] : ["c-1"]);
    }

    // The page that had not heard the reply start drew its send as sent, so the hub names the send
    // and the page takes it off again.
    [Fact]
    public async Task ASendQueuedAsAStopLands_IsHandedBack_NamingTheSendItWas()
    {
        var told = TellsOfReturns();
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        var vouching = _accounts.HoldNext();
        var martas = Read(marta.SendMessage(TopicId, "second", "c-2", null, null, CancellationToken.None));
        await vouching.Asked;

        await fran.CancelTopic(TopicId);
        vouching.Answer();
        await Task.WhenAll(wire.Ended, martas.Ended);

        Snapshot(told).Select(Told).ShouldBe(["account:marta topic-1 default c-2"]);
        (await marta.TakeReturned(TopicId)).ShouldHaveSingleItem().CorrelationId.ShouldBe("c-2");
        (await SentSoFarAsync()).ShouldBe(["first"]);
    }

    // The page that drew the send takes it off and gives its words back.
    [Fact]
    public async Task ASendQueuedBehindARunningReplyAndRefused_SaysItsWireRefusesTheSend()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        _accounts.SignOut("session-2");

        var martas = Read(marta.SendMessage(TopicId, "second", "c-2", null, null, CancellationToken.None));
        await Eventually.Until(() => martas.Chunks().Any(c => c.Error is not null), "the send is refused");

        martas.Chunks().Single(c => c.Error is not null).RefusedSend.ShouldBeTrue();
        await FinishTurnAsync("answer one");
        await Task.WhenAll(wire.Ended, martas.Ended);
    }

    [Fact]
    public async Task ATurnEndingAsTheStopReachesTheAgent_StartsNothing_AndTheWholeQueueIsReturned()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "third", "c-3", null)).ShouldBeTrue();

        _inboxClock.WhenNextPutInTheInbox(() =>
        {
            FinishTurnAsync("answer one").GetAwaiter().GetResult();
            _inboxClock.WaitForAnotherPut(TimeSpan.FromSeconds(2));
        });
        await fran.CancelTopic(TopicId);
        await wire.Ended;
        await Eventually.Settle();

        (await SentSoFarAsync()).ShouldBe(["first"]);
        (await fran.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["second", "third"]);
    }

    // The stop ends the stream before the agent hears the cancel, so a send in between opens a stream
    // of its own: ahead of the cancel, the cancel would take its turn too.
    [Fact]
    public async Task ASendOpeningAStreamAsTheStopReachesTheAgent_ReachesItAfterTheCancel_AndIsAnswered()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var stopped = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");

        Wire? next = null;
        _inboxClock.WhenNextPutInTheInbox(() =>
        {
            next = Read(marta.SendMessage(TopicId, "new", "c-2", null, null, CancellationToken.None));
            _inboxClock.WaitForAnotherPut(TimeSpan.FromSeconds(2));
        });
        await fran.CancelTopic(TopicId);
        await stopped.Ended;
        await AgentWasSentAsync("new");

        (await ArrivedSoFarAsync()).ShouldBe(["first", "cancel", "new"]);
        await FinishTurnAsync("answer new");
        await next!.Ended;
        next.Said().ShouldBe(["user: new", "agent: answer new"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AWithdrawalAfterAStop_IsToldTheMessageWentBackToTheComposer(bool takingBack, bool takenAlready)
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "from marta", "c-2", null)).ShouldBeTrue();
        var queuedId = (await marta.GetQueue(TopicId)).Items.ShouldHaveSingleItem().Id;
        await fran.CancelTopic(TopicId);
        await wire.Ended;
        if (takenAlready)
        {
            (await marta.TakeReturned(TopicId)).ShouldHaveSingleItem();
        }

        var refused = await Should.ThrowAsync<HubException>(() => takingBack
            ? marta.TakeBackQueued(TopicId, queuedId)
            : marta.RemoveQueued(TopicId, queuedId));

        refused.Message.ShouldBe(TopicRefusals.ReturnedToComposer);
    }

    [Fact]
    public async Task DeletingTheTopic_DropsWhatAStopReturned()
    {
        GivenTheTopic(owner: "fran", shared: true);
        _store.Setup(s => s.GetTopicAsync("home", "jack", 7, TopicId))
            .ReturnsAsync(new TopicMetadata(TopicId, 7, 42, "jack", "Chat", DateTimeOffset.UtcNow, null,
                OwnerId: "fran", TenantId: "home", Shared: true));
        _store.Setup(s => s.GetSideChatsAsync("home", "jack", TopicId)).ReturnsAsync([]);
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "marta one", "c-2", null)).ShouldBeTrue();
        await fran.CancelTopic(TopicId);
        await wire.Ended;

        await fran.DeleteTopic("jack", TopicId, 7, 42);

        (await marta.TakeReturned(TopicId)).ShouldBeEmpty();
    }
}
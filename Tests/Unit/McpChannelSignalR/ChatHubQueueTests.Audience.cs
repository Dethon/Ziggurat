using Domain.DTOs.WebChat;
using Domain.Security;
using McpChannelSignalR.Hubs;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

public sealed partial class ChatHubQueueTests
{
    [Fact]
    public async Task TheQueue_IsToldToThePrivateTopicsAudience_InTheOrderItWillRun()
    {
        GivenTheTopic(owner: "fran", shared: false);
        var told = TellsOfTheQueue();
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");

        (await fran.EnqueueMessage(TopicId, "second", "c-2", null, [_photo])).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "third", "c-3", null)).ShouldBeTrue();

        Latest(told).Items.Select(i => (i.Content, i.FileCount, i.SenderName)).ShouldBe(
            [("second", 1, "Fran"), ("third", 0, "Fran")]);
        told.Select(t => t.Group).Distinct().Order().ShouldBe(
            ["space:home:default:sees-all", "space:home:default:user:fran"]);

        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("second");
        await Eventually.Until(() => Latest(told).Items.Count == 1, "the queue is told its head left");
        Latest(told).Items.ShouldHaveSingleItem().Content.ShouldBe("third");

        await FinishTurnAsync("answer two");
        await AgentWasSentAsync("third");
        await Eventually.Until(() => Latest(told).Items.Count == 0, "the queue is told its last message left");
        await FinishTurnAsync("answer three");
        await wire.Ended;
    }

    [Fact]
    public async Task TheQueueAskedFor_IsAnsweredAsItIsTold_WithTheRevisionItWasReadAt()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var told = TellsOfTheQueue();
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null, [_photo])).ShouldBeTrue();

        var asked = await fran.GetQueue(TopicId);

        var latest = Latest(told);
        (asked.TopicId, asked.Revision, asked.SpaceSlug).ShouldBe((TopicId, latest.Revision, "default"));
        asked.Items.ShouldBe(latest.Items);
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("second");
        await FinishTurnAsync("answer two");
        await wire.Ended;
    }

    [Fact]
    public async Task TheQueue_IsToldToTheAudienceTheTopicHasAsItChanges_ShareAndUnshareIncluded()
    {
        GivenTheTopic(owner: "fran", shared: false);
        var told = TellsOfTheQueue();
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        string[] privately = ["space:home:default:sees-all", "space:home:default:user:fran"];

        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();
        GroupsToldLast(told).ShouldBe(privately);

        await ShareAsync(fran, shared: true);
        (await fran.EnqueueMessage(TopicId, "third", "c-3", null)).ShouldBeTrue();
        GroupsToldLast(told).ShouldBe(["space:home:default"]);

        await ShareAsync(fran, shared: false);
        (await fran.EnqueueMessage(TopicId, "fourth", "c-4", null)).ShouldBeTrue();
        GroupsToldLast(told).ShouldBe(privately);

        foreach (var (answer, next) in new[] { ("one", "second"), ("two", "third"), ("three", "fourth") })
        {
            await FinishTurnAsync($"answer {answer}");
            await AgentWasSentAsync(next);
        }

        await FinishTurnAsync("answer four");
        await wire.Ended;
    }

    [Fact]
    public async Task UnsharingATopic_PullsTheMembersQueuedMessages_AndHandsThemToThemAlone()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var told = TellsOfReturns();
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "marta one", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "fran two", "c-3", null)).ShouldBeTrue();

        await ShareAsync(fran, shared: false);

        (await fran.GetQueue(TopicId)).Items.Select(i => i.Content).ShouldBe(["fran two"]);
        Snapshot(told).Single(t => t.Group == "account:marta").Notification.Unshared.ShouldBeTrue();
        marta.TakeUnshared().Select(m => m.Content).ShouldBe(["marta one"]);
        marta.TakeUnshared().ShouldBeEmpty();
        fran.TakeUnshared().ShouldBeEmpty();
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("fran two");
        await FinishTurnAsync("answer two");
        await wire.Ended;
        (await SentSoFarAsync()).ShouldBe(["first", "fran two"]);
    }

    [Fact]
    public async Task UnsharingATopic_HandsAMemberTheWordsAStopReturnedThatTheyHadNotTaken()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "marta one", "c-2", null)).ShouldBeTrue();
        await fran.CancelTopic(TopicId);
        await wire.Ended;

        await ShareAsync(fran, shared: false);

        marta.TakeUnshared().Select(m => m.Content).ShouldBe(["marta one"]);
    }

    // "admitted": still being vouched for as it is queued; "dispatched": as the next to run.
    [Theory]
    [InlineData("admitted")]
    [InlineData("dispatched")]
    public async Task AMembersMessageInFlightAsTheTopicIsUnshared_IsHandedToThem_AndNeverRun(string stage)
    {
        GivenTheTopic(owner: "fran", shared: true);
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        Task<bool>? admitting = null;
        HeldAnswer vouching;
        if (stage == "admitted")
        {
            vouching = _accounts.HoldNext();
            admitting = marta.EnqueueMessage(TopicId, "marta one", "c-2", null);
            await vouching.Asked;
            (await fran.EnqueueMessage(TopicId, "fran two", "c-3", null)).ShouldBeTrue();
        }
        else
        {
            (await marta.EnqueueMessage(TopicId, "marta one", "c-2", null)).ShouldBeTrue();
            (await fran.EnqueueMessage(TopicId, "fran two", "c-3", null)).ShouldBeTrue();
            vouching = _accounts.HoldNext();
            await FinishTurnAsync("answer one");
            await vouching.Asked;
        }

        await ShareAsync(fran, shared: false);
        vouching.Answer();
        if (admitting is not null)
        {
            (await admitting).ShouldBeTrue();
            await FinishTurnAsync("answer one");
        }

        await AgentWasSentAsync("fran two");
        await FinishTurnAsync("answer two");
        await wire.Ended;
        await Eventually.Settle();
        (await SentSoFarAsync()).ShouldBe(["first", "fran two"]);
        marta.TakeUnshared().Select(m => m.Content).ShouldBe(["marta one"]);
    }

    // Nothing ran as they sent it, so their turn was to start at once and no queue ever held it.
    [Fact]
    public async Task AMembersMessageStartingATurnAsTheTopicIsUnshared_IsHandedToThem_AndNeverRun()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var returns = TellsOfReturns();
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var vouching = _accounts.HoldNext();
        var sending = SendAsync(marta, "marta one", "c-1").AsTask();
        await vouching.Asked;

        await ShareAsync(fran, shared: false);
        vouching.Answer();

        (await sending).Outcome.ShouldBe(SendOutcome.Queued);
        Snapshot(returns).ShouldHaveSingleItem().Notification.Unshared.ShouldBeTrue();
        marta.TakeUnshared().Select(m => m.Content).ShouldBe(["marta one"]);
        (await fran.IsProcessing(TopicId)).ShouldBeFalse();
        (await SentSoFarAsync()).ShouldBeEmpty();
    }

    private async Task ShareAsync(ChatHub owner, bool shared)
    {
        _store.Setup(s => s.GetTopicAsync("home", "jack", 7, TopicId))
            .ReturnsAsync(await _store.Object.GetTopicByChatIdAndThreadIdAsync("jack", 7, 42));
        _store.Setup(s => s.SetTopicSharedAsync("home", "jack", 7, TopicId, shared))
            .Returns(() =>
            {
                GivenTheTopic(owner: "fran", shared);
                return _store.Object.GetTopicByChatIdAndThreadIdAsync("jack", 7, 42);
            });
        await owner.SetTopicShared("jack", 7, TopicId, shared);
    }

    [Fact]
    public async Task ThePrivateTopicsQueue_IsAnsweredToWhoeverSeesTheTopic_AndAsNoSuchConversationToAnyoneElse()
    {
        GivenTheTopic(owner: "fran", shared: false);
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var ana = HubFor(Caller(new ForwardedAccount("ana", "home", ["member", ForwardedAccount.SeesAllRole], SessionId: "session-3")), "Ana");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "second", "c-2", null)).ShouldBeTrue();

        var refused = await Should.ThrowAsync<HubException>(() => marta.GetQueue(TopicId));

        refused.Message.ShouldBe(TopicRefusals.NoSuchConversation);
        (await ana.GetQueue(TopicId)).Items.Select(item => item.Content).ShouldBe(["second"]);
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("second");
        await FinishTurnAsync("answer two");
        await wire.Ended;
    }
}
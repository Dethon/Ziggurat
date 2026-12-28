using Domain.Channels;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.McpTools;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

public sealed partial class ChatHubQueueTests
{
    // A steer comes in at the running turn's next tool boundary, but is written on the stream only
    // where the reply splits.
    [Fact]
    public async Task ASteer_IsSentAtOnceAheadOfTheQueue_AndWrittenOnTheStreamAfterTheRunningTurnEnds()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer me", "c-3", null)).ShouldBeTrue();

        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));

        await AgentWasSentAsync("steer me");
        SentAsSteers().ShouldBe(["steer me"]);
        (await fran.GetQueue(TopicId)).Items.Select(i => i.Content).ShouldBe(["older"]);
        await Eventually.Until(() => wire.Said().Contains("user: first"), "the first message is drawn");
        await Eventually.Settle();
        wire.Said().ShouldBe(["user: first"]);

        await FinishTurnAsync("cut short");
        await Eventually.Until(() => wire.Said().Contains("user: steer me"), "the steer is written once the turn ends");
        await Eventually.Settle();
        Sent().ShouldBe(["first", "steer me"]);
        await FinishTurnAsync("answer to the steer");
        await AgentWasSentAsync("older");
        await FinishTurnAsync("answer to older");

        await wire.Ended;
        wire.Said().ShouldBe([
            "user: first", "agent: cut short",
            "user: steer me", "agent: answer to the steer",
            "user: older", "agent: answer to older"
        ]);
    }

    // A fire acting for a person is theirs to steer where it opened the stream (user's decision,
    // 2026-12-09): the announce says whom it acts for, and its end, an agent-started turn's, is the
    // steered turn's end, where the steer is written.
    [Fact]
    public async Task ASteer_IntoAFireActingForItsSender_IsSent_AndWrittenWhereTheFireEnds()
    {
        var fran = HubFor(new SignedInCaller());
        _streamService.AttachTurn(TopicId, "[Login handoff finished]", "login", new Account("home", "fran"), "fire");
        (await fran.GetQueue(TopicId)).RunningFor.ShouldBe("fran");
        (await fran.EnqueueMessage(TopicId, "steer me", "c-1", null)).ShouldBeTrue();

        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));

        await AgentWasSentAsync("steer me");
        SentAsSteers().ShouldBe(["steer me"]);
        await Eventually.Settle();
        Drawn().ShouldNotContain("steer me");

        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = ConversationId, Content = "cut short", ContentType = ReplyContentType.Text,
            IsComplete = true, MessageId = "fire", TurnKey = "fire", AgentInitiated = true
        });
        await Eventually.Until(() => Drawn().Contains("steer me"), "the steer is written once the fire ends");
        (await fran.GetQueue(TopicId)).Steering.ShouldBeEmpty();
        _streamService.IsStreaming(TopicId).ShouldBeTrue();

        await FinishTurnAsync("answer to the steer", TurnKeyOf("steer me"));
        _streamService.IsStreaming(TopicId).ShouldBeFalse();
    }

    private IReadOnlyList<string?> Drawn() =>
        [.. (_streamService.GetStreamState(TopicId)?.BufferedMessages ?? []).Where(m => m.UserMessage is not null).Select(m => m.Content)];

    [Theory]
    [InlineData("another member's turn")]
    [InlineData("nobody's fire")]
    [InlineData("another member's fire")]
    [InlineData("another member's message")]
    public async Task ASteer_IsRefused_ForAnotherMembersTurn_AFireNotTheirs_OrAnotherMembersMessage(string running)
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        IAsyncEnumerable<ChatStreamMessage>? opened = null;
        switch (running)
        {
            case "another member's turn":
                opened = marta.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None);
                break;
            case "nobody's fire":
                // As create_conversation announces a schedule's turn in the topic.
                _streamService.AttachTurn(TopicId, "summarize my mail", "scheduler", actsFor: null, "fire");
                break;
            case "another member's fire":
                _streamService.AttachTurn(TopicId, "summarize my mail", "scheduler", new Account("home", "marta"), "fire");
                break;
            default:
                opened = fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None);
                break;
        }

        var wire = opened is null ? null : Read(opened);
        if (wire is not null)
        {
            await AgentWasSentAsync("first");
        }

        (await fran.EnqueueMessage(TopicId, "steer me", "c-2", null)).ShouldBeTrue();
        var steerer = running == "another member's message" ? marta : fran;

        var queued = IdOf(await fran.GetQueue(TopicId), "steer me");
        var refused = await Should.ThrowAsync<HubException>(() => steerer.SteerQueued(TopicId, queued));

        refused.Message.ShouldBe(running == "another member's message" ? TopicRefusals.NotTheSenders : TopicRefusals.NotYourTurn);
        (await fran.GetQueue(TopicId)).Items.Select(i => i.Content).ShouldBe(["steer me"]);
        await Eventually.Settle();
        SentAsSteers().ShouldBeEmpty();
    }

    // Steered from another device, which would send what the signed-out one left behind.
    [Fact]
    public async Task ASteerOfAMessageFromASessionSignedOutSince_IsRefused_AndTheMessageKeepsItsPlace()
    {
        var fran = HubFor(new SignedInCaller());
        var franOnThePhone = HubFor(CallerAs("fran", "session-phone"));
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await franOnThePhone.EnqueueMessage(TopicId, "steer me", "c-2", null)).ShouldBeTrue();

        var queued = IdOf(await fran.GetQueue(TopicId), "steer me");

        _accounts.SignOut("session-phone");
        var refused = await Should.ThrowAsync<HubException>(() => fran.SteerQueued(TopicId, queued));

        refused.Message.ShouldContain("signed out");
        (await fran.GetQueue(TopicId)).Items.Select(i => i.Content).ShouldBe(["steer me"]);
        await Eventually.Until(() => wire.Said().Contains("user: first"), "the first message is drawn");
        await Eventually.Settle();
        SentAsSteers().ShouldBeEmpty();
        wire.Said().ShouldBe(["user: first"]);
    }

    [Fact]
    public async Task TheQueue_SaysWhoseOwnTurnIsRunning_AsEachTurnStarts()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await marta.EnqueueMessage(TopicId, "from marta", "c-2", null)).ShouldBeTrue();
        (await fran.GetQueue(TopicId)).RunningFor.ShouldBe("fran");
        var told = TellsOfTheQueue();

        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("from marta");

        await Eventually.Until(() => Latest(told) is { RunningFor: "marta" }, "the pages are told marta's turn runs");
        (await fran.GetQueue(TopicId)).RunningFor.ShouldBe("marta");
        await FinishTurnAsync("answer two");
        await wire.Ended;
    }

    // Ending the running turn on the stream would end the reply the person is reading.
    [Fact]
    public async Task ASteerTheAgentDoesNotHear_GoesBackToTheHeadOfTheQueue_AndTheRunningTurnIsLeftAlone()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer me", "c-3", null)).ShouldBeTrue();
        var queued = IdOf(await fran.GetQueue(TopicId), "steer me");

        _inboxClock.Advance(ChannelInbox._liveSubscriberFreshness + TimeSpan.FromSeconds(1));
        var refused = await Should.ThrowAsync<HubException>(() => fran.SteerQueued(TopicId, queued));

        refused.Message.ShouldBe(TopicRefusals.NotLive);
        (await fran.GetQueue(TopicId)).Items.Select(i => i.Content).ShouldBe(["steer me", "older"]);
        _streamService.IsStreaming(TopicId).ShouldBeTrue();
        wire.Said().ShouldBe(["user: first"]);
        // An agent that comes back runs it as the queue's, and must not find it waiting as a steer as well.
        (await SentSoFarAsync()).ShouldBe(["first"]);
    }

    [Fact]
    public async Task AFireEndingWhileTheSteeredTurnRuns_LeavesTheSteerWaiting_UntilThePersonsTurnEnds()
    {
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "steer me", "c-2", null)).ShouldBeTrue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        await AgentWasSentAsync("steer me");

        // As create_conversation announces a schedule's turn in the topic, and send_reply ends it.
        _streamService.AttachTurn(TopicId, "summarize my mail", "scheduler", new Account("home", "fran"), "fire");
        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = ConversationId, Content = "your mail", ContentType = ReplyContentType.Text,
            IsComplete = true, MessageId = "fire", TurnKey = "fire", AgentInitiated = true
        });
        await Eventually.Settle();

        wire.Said().ShouldNotContain("user: steer me");
        _streamService.IsStreaming(TopicId).ShouldBeTrue();

        await FinishTurnAsync("done");
        await Eventually.Until(() => wire.Said().Contains("user: steer me"), "the steer is written once the person's turn ends");
        await FinishTurnAsync("answer to the steer");
        await wire.Ended;
        wire.Said().ShouldBe([
            "user: first", "agent: your mail", "agent: done",
            "user: steer me", "agent: answer to the steer"
        ]);
    }

    [Fact]
    public async Task ASteer_IsToldAsSteering_ApartFromTheQueue_UntilTheRunningTurnEndsAndDrawsIt()
    {
        GivenTheTopic(owner: "fran", shared: false);
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "older", "c-2", null)).ShouldBeTrue();
        (await fran.EnqueueMessage(TopicId, "steer me", "c-3", null)).ShouldBeTrue();
        var told = TellsOfTheQueue();

        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));

        var steering = await fran.GetQueue(TopicId);
        steering.Items.Select(i => i.Content).ShouldBe(["older"]);
        (steering.Steering ?? []).Select(i => i.Content).ShouldBe(["steer me"]);
        (Latest(told).Steering ?? []).Select(i => i.Content).ShouldBe(["steer me"]);

        await FinishTurnAsync("cut short");

        await Eventually.Until(
            () => Latest(told) is { Steering: [] or null } latest && latest.Revision > steering.Revision,
            "the pages are told the steer was drawn");
        await Eventually.Until(() => wire.Said().Contains("user: steer me"), "the steer is drawn");
        (await fran.GetQueue(TopicId)).Steering.ShouldBeEmpty();
        await FinishTurnAsync("answer to the steer");
        await AgentWasSentAsync("older");
        await FinishTurnAsync("answer to older");
        await wire.Ended;
    }

    [Fact]
    public async Task AStopWithOnlyASteerWaiting_TellsThePagesItNoLongerSteers()
    {
        GivenTheTopic(owner: "fran", shared: false);
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "steer me", "c-2", null)).ShouldBeTrue();
        var told = TellsOfTheQueue();
        await fran.SteerQueued(TopicId, IdOf(await fran.GetQueue(TopicId), "steer me"));
        var steering = Latest(told);

        await fran.CancelTopic(TopicId);
        await wire.Ended;

        Latest(told).Revision.ShouldBeGreaterThan(steering.Revision);
        (Latest(told).Steering ?? []).ShouldBeEmpty();
    }

    // A page still offering Steer now would only be refused for it.
    [Fact]
    public async Task AFireAttachingMidTurn_TellsThePagesTheRunningTurnIsNobodysToSteer()
    {
        GivenTheTopic(owner: "fran", shared: false);
        var fran = HubFor(new SignedInCaller());
        var wire = Read(fran.SendMessage(TopicId, "first", "c-1", null, null, CancellationToken.None));
        await AgentWasSentAsync("first");
        (await fran.EnqueueMessage(TopicId, "steer me", "c-2", null)).ShouldBeTrue();
        var before = await fran.GetQueue(TopicId);
        before.RunningFor.ShouldBe("fran");
        var told = TellsOfTheQueue();

        await CreateConversationTool.McpRun(
            "jack", "", "scheduler", ToolServices(), initialPrompt: "summarize my mail",
            existingConversationId: ConversationId);

        await Eventually.Until(
            () => Snapshot(told).Any(t => t.Notification.Revision > before.Revision && t.Notification.RunningFor is null),
            "the pages are told nobody's own turn runs");
        Latest(told).Items.Select(i => i.Content).ShouldBe(["steer me"]);
        await FinishTurnAsync("done");
    }
}
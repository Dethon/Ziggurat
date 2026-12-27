using Domain.Agents;
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using McpChannelSignalR.Hubs;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// The one send: answered with what became of the turn, its reply followed by the wire any page follows one by.
public sealed partial class ChatHubQueueTests
{
    private static ValueTask<SendReceipt> SendAsync(ChatHub hub, string words, string sentAs) =>
        SendAsync(hub, new TurnRequest(TopicId, sentAs, words));

    private static ValueTask<SendReceipt> SendAsync(ChatHub hub, TurnRequest request) => hub.SendTurn(request).SingleAsync();

    private List<StreamStartedNotification> TellsOfStarts()
    {
        var told = new List<StreamStartedNotification>();
        _sender.Setup(s => s.SendToGroupAsync(
                It.IsAny<string>(), "OnStreamStarted", It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, object notification, CancellationToken _) =>
            {
                lock (told)
                {
                    told.Add((StreamStartedNotification)notification);
                }
            })
            .Returns(Task.CompletedTask);
        return told;
    }

    [Fact]
    public async Task ASendOnAnIdleTopic_Started_NamesTheStreamItsReplyIsFollowedOn()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var starts = TellsOfStarts();
        var fran = HubFor(new SignedInCaller());

        var receipt = await SendAsync(fran, "hola", "c-1");

        receipt.Outcome.ShouldBe(SendOutcome.Started);
        var state = (await fran.GetStreamState(TopicId)).ShouldNotBeNull();
        state.Stream.ShouldNotBeNull().ShouldBe(receipt.Stream.ShouldNotBeNull());
        Snapshot(starts).Select(s => s.Stream).ShouldBe([receipt.Stream]);
        var wire = Read(fran.ResumeStreamFrom(TopicId, null, CancellationToken.None));
        await AgentWasSentAsync("hola");
        await FinishTurnAsync("answer");
        await wire.Ended;
        wire.Said().ShouldBe(["user: hola", "agent: answer"]);
    }

    [Fact]
    public async Task ASendBehindARunningReply_IsQueued_AndRunsNext()
    {
        var fran = HubFor(new SignedInCaller());
        var first = await SendAsync(fran, "first", "c-1");
        await AgentWasSentAsync("first");
        var wire = Read(fran.ResumeStreamFrom(TopicId, null, CancellationToken.None));

        var second = await SendAsync(fran, "second", "c-2");

        second.ShouldBe(new SendReceipt(SendOutcome.Queued, Stream: first.Stream));
        (await fran.GetQueue(TopicId)).Items.Select(i => i.Content).ShouldBe(["second"]);
        await FinishTurnAsync("answer one");
        await AgentWasSentAsync("second");
        await FinishTurnAsync("answer two");
        await wire.Ended;
        wire.Said().ShouldBe(["user: first", "agent: answer one", "user: second", "agent: answer two"]);
    }

    // Nobody else in a shared topic hears of words that went back to whoever wrote them.
    [Fact]
    public async Task ARefusedSend_IsAnsweredToItsSenderAlone_AndLeavesNothingBehind()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var starts = TellsOfStarts();
        var fran = HubFor(new SignedInCaller());
        _accounts.SignOut("session-1");

        var receipt = await SendAsync(fran, "hola", "c-1");

        receipt.ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.SignedOut));
        _lines.Told.ShouldBeEmpty();
        _streamService.IsStreaming(TopicId).ShouldBeFalse();
        (await SentSoFarAsync()).ShouldBeEmpty();
        Snapshot(starts).ShouldBeEmpty();
        await Eventually.Settle();
        _phones.Verify(p => p.SendToSpaceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PushNotice>(), It.IsAny<CancellationToken>()), Times.Never);
        _phones.Verify(p => p.SendToPersonAsync(It.IsAny<Account>(), It.IsAny<string>(), It.IsAny<PushNotice>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APageOpeningATopicWhileASendIsBeingChecked_IsNotShownItsWords()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var vouching = _accounts.HoldNext();
        var sending = SendAsync(fran, "hola", "c-1");
        await vouching.Asked;

        var opened = await marta.GetStreamState(TopicId);

        opened?.CurrentPrompt.ShouldBeNullOrEmpty();
        vouching.Answer();
        (await sending).Outcome.ShouldBe(SendOutcome.Started);
        (await marta.GetStreamState(TopicId))!.CurrentPrompt.ShouldBe("hola");
    }

    // Handed back to the composer, it must not run when the agent comes back.
    [Fact]
    public async Task ASendNoAgentIsThereFor_IsRefused_AndIsNotKeptForOneThatComesBack()
    {
        var fran = HubFor(new SignedInCaller());
        _inboxClock.Advance(TimeSpan.FromMinutes(5));

        var receipt = await SendAsync(fran, "hola", "c-1");

        receipt.ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.NotLive));
        _lines.Told.ShouldBeEmpty();
        _streamService.IsStreaming(TopicId).ShouldBeFalse();
        (await SentSoFarAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASendNamingAnotherConversationsFile_IsRefused()
    {
        var fran = HubFor(new SignedInCaller());
        var elsewhere = await UploadAsync(elsewhere: true);

        var receipt = await SendAsync(fran, new TurnRequest(TopicId, "c-1", "look", Attachments: [elsewhere]));

        receipt.ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.NotYourFiles));
        (await SentSoFarAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASendInATopicNoLongerTheirsToSee_IsRefusedAsForNoSuchConversation()
    {
        GivenTheTopic(owner: "marta", shared: false);
        var fran = HubFor(new SignedInCaller());

        (await SendAsync(fran, "hola", "c-1")).ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.NoSuchConversation));
    }

    // Deleted on another device while this page showed its own copy: the page opens a session for it as for one it
    // is about to save, and a turn run there is in nobody's list.
    [Fact]
    public async Task ASendInADeletedConversation_IsRefusedAsForNoSuchConversation_AndRunsNowhere()
    {
        NoTopicIsKept();
        var fran = HubFor(new SignedInCaller());

        (await SendAsync(fran, "hola", "c-1")).ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.NoSuchConversation));
        (await SentSoFarAsync()).ShouldBeEmpty();
        _streamService.IsStreaming(TopicId).ShouldBeFalse();
    }

    // Deleted under a page that has it open: its session went with it.
    [Fact]
    public async Task ASendWhoseSessionWentWithItsConversation_IsRefusedAsForNoSuchConversation()
    {
        _sessionService.EndSession(TopicId);
        var fran = HubFor(new SignedInCaller());

        (await SendAsync(fran, "hola", "c-1")).ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.NoSuchConversation));
    }

    // The answer was lost with the connection: the page asks again, and the message is taken once.
    [Fact]
    public async Task ASendAskedAgainUnderItsId_IsAnsweredTheSame_AndTakenOnce()
    {
        var fran = HubFor(new SignedInCaller());
        var back = HubFor(new SignedInCaller());
        var vouching = _accounts.HoldNext();
        var lost = SendAsync(fran, "hola", "c-1").AsTask();
        await vouching.Asked;
        var again = SendAsync(back, "hola", "c-1").AsTask();
        vouching.Answer();

        (await again).ShouldBe(await lost);
        (await SendAsync(back, "hola", "c-1")).ShouldBe(await lost);
        await AgentWasSentAsync("hola");
        (await SentSoFarAsync()).ShouldBe(["hola"]);
    }

    [Fact]
    public async Task AnIdAnotherPersonSentUnder_IsTheirSendsAlone()
    {
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");

        await SendAsync(fran, "from fran", "c-1");
        var theirs = await SendAsync(marta, "from marta", "c-1");

        theirs.Outcome.ShouldBe(SendOutcome.Queued);
        (await fran.GetQueue(TopicId)).Items.Select(i => i.Content).ShouldBe(["from marta"]);
    }

    [Fact]
    public async Task AStopWhileASendIsBeingChecked_HandsItBack()
    {
        var told = TellsOfReturns();
        var fran = HubFor(new SignedInCaller());
        var vouching = _accounts.HoldNext();
        var sending = SendAsync(fran, "hola", "c-1");
        await vouching.Asked;
        await fran.CancelTopic(TopicId);
        vouching.Answer();

        (await sending).Outcome.ShouldBe(SendOutcome.Queued);
        Snapshot(told).Select(Told).ShouldBe(["account:fran topic-1 default c-1"]);
        (await fran.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["hola"]);
        (await ArrivedSoFarAsync()).ShouldBe(["cancel"]);
    }

    // Sent and stopped in one breath: the stop is no wait for the lookup the send is still in, and what it stopped is
    // the reply the message was sent behind.
    [Fact]
    public async Task AStopThatOvertakesASend_HandsItBack_AndNothingRunsBehindTheCancel()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var fran = HubFor(new SignedInCaller());
        await SendAsync(fran, "first", "c-1");
        await AgentWasSentAsync("first");
        var lookup = new TaskCompletionSource();
        _store.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("jack", 7, 42)).Returns(async () =>
        {
            await lookup.Task;
            return TopicOf(owner: "fran", shared: true);
        });
        var sending = SendAsync(fran, "second", "c-2").AsTask();
        GivenTheTopic(owner: "fran", shared: true);

        await fran.CancelTopic(TopicId);
        lookup.SetResult();

        (await sending).Outcome.ShouldBe(SendOutcome.Queued);
        (await fran.TakeReturned(TopicId)).Select(m => m.Content).ShouldBe(["second"]);
        (await ArrivedSoFarAsync()).ShouldBe(["first", "cancel"]);
        _streamService.IsStreaming(TopicId).ShouldBeFalse();
    }

    // Between the refusal of the send before it and its own start, a page joining draws the message from its name in
    // the state, and then has it from the wire: one message, by the id it was sent with.
    [Fact]
    public async Task AMessageAboutToRun_IsNamedToAJoiningPage_ByTheIdItWasSentWith()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var vouching = _accounts.HoldNext();
        var refused = SendAsync(fran, "from fran", "c-1");
        await vouching.Asked;
        await SendAsync(marta, "from marta", "c-2");
        _accounts.SignOut("session-1");
        var starting = _accounts.HoldNext();
        vouching.Answer();
        await refused;
        await starting.Asked;

        var state = (await marta.GetStreamState(TopicId)).ShouldNotBeNull();

        (state.CurrentPrompt, state.CurrentPromptSentAs).ShouldBe(("from marta", "c-2"));
        starting.Answer();
        await AgentWasSentAsync("from marta");
        (await marta.GetStreamState(TopicId))!.CurrentPromptSentAs.ShouldBe("c-2");
    }

    // The stream the refused send opened was told to nobody, and the message behind it is its first turn.
    [Fact]
    public async Task AMessageQueuedBehindASendThenRefused_Runs_AndThePagesAreToldItsStreamStarted()
    {
        GivenTheTopic(owner: "fran", shared: true);
        var starts = TellsOfStarts();
        var fran = HubFor(new SignedInCaller());
        var marta = HubFor(CallerAs("marta", "session-2"), "Marta");
        var vouching = _accounts.HoldNext();
        var refused = SendAsync(fran, "from fran", "c-1");
        await vouching.Asked;
        var queued = await SendAsync(marta, "from marta", "c-2");
        _accounts.SignOut("session-1");
        vouching.Answer();

        (await refused).Outcome.ShouldBe(SendOutcome.Refused);
        await AgentWasSentAsync("from marta");
        await Eventually.Until(() => Snapshot(starts).Any(s => s.Stream == queued.Stream), "the pages are told");
        var wire = Read(marta.ResumeStreamFrom(TopicId, null, CancellationToken.None));
        await FinishTurnAsync("answer");
        await wire.Ended;
        wire.Said().ShouldBe(["user: from marta", "agent: answer"]);
    }

    // Behind a running reply the message it answers is no longer the conversation's last.
    [Fact]
    public async Task ARerollOrAContinueBehindARunningReply_IsRefused()
    {
        GivenACutOffReply();
        var fran = HubFor(new SignedInCaller());
        await SendAsync(fran, "first", "c-1");
        await AgentWasSentAsync("first");

        var reroll = await SendAsync(fran, new TurnRequest(TopicId, "c-2", "hola", RerunOf: "u1"));
        var carryOn = await SendAsync(fran, new TurnRequest(TopicId, "c-3", Continuation: true));

        reroll.ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.ReplyRunning));
        carryOn.ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.ReplyRunning));
        (await SentSoFarAsync()).ShouldBe(["first"]);
    }

    [Fact]
    public async Task AContinue_AsksForTheCutOffReplyToGoOn_AndIsRefusedWhereNoneWasCutOff()
    {
        var fran = HubFor(new SignedInCaller());
        (await SendAsync(fran, new TurnRequest(TopicId, "c-1", Continuation: true)))
            .ShouldBe(new SendReceipt(SendOutcome.Refused, TopicRefusals.NothingToContinue));

        GivenACutOffReply();
        (await SendAsync(fran, new TurnRequest(TopicId, "c-2", Continuation: true))).Outcome.ShouldBe(SendOutcome.Started);

        await AgentWasSentAsync(Continuation.Instruction);
        (await fran.GetStreamState(TopicId))!.CurrentPrompt.ShouldBeNullOrEmpty();
    }

    // A page reads a reply's state and then opens its wire. Over in between, the reply would stay cut where the
    // state left it, with nothing to say so.
    [Fact]
    public async Task AReplyOverBetweenItsStateAndItsWire_IsCarriedToItsEnd()
    {
        var fran = HubFor(new SignedInCaller());
        await SendAsync(fran, "a story", "c-1");
        await AgentWasSentAsync("a story");
        await StreamAsync("Once upon", messageId: "m-1");
        var seen = StreamSeen.Of((await fran.GetStreamState(TopicId))!);
        await StreamAsync(" a time", messageId: "m-1");
        await FinishTurnAsync("The end");

        var wire = Read(fran.ResumeStreamFrom(TopicId, seen, CancellationToken.None));

        await wire.Ended.WaitAsync(TimeSpan.FromSeconds(5));
        wire.Said().ShouldBe(["agent:  a time", "agent: The end"]);
    }

    // The page's state is of the reply before: it is handed the rest of that one, and told of the one that follows.
    [Fact]
    public async Task AResumeOfAReplyAnotherHasFollowed_EndsAtOnce_AndCarriesNothingOfTheNext()
    {
        var fran = HubFor(new SignedInCaller());
        await SendAsync(fran, "first", "c-1");
        await AgentWasSentAsync("first");
        var seen = StreamSeen.Of((await fran.GetStreamState(TopicId))!);
        await FinishTurnAsync("answer one");
        await SendAsync(fran, "second", "c-2");

        var wire = Read(fran.ResumeStreamFrom(TopicId, seen, CancellationToken.None));

        await wire.Ended.WaitAsync(TimeSpan.FromSeconds(5));
        wire.Said().ShouldBe(["agent: answer one"]);
    }

    // The place it held on the stream would otherwise keep the topic answering for good.
    [Fact]
    public async Task ASendWhoseCheckFaults_LeavesNoStreamBehind_AndCanBeAskedAgain()
    {
        var fran = HubFor(new SignedInCaller());
        _accounts.FailNext(new IOException("the answer could not be read"));

        await Should.ThrowAsync<IOException>(() => SendAsync(fran, "hola", "c-1").AsTask());

        _streamService.IsStreaming(TopicId).ShouldBeFalse();
        (await SendAsync(fran, "hola", "c-1")).Outcome.ShouldBe(SendOutcome.Started);
    }

    // A turn already with the agent is no failed send for a push that could not be made.
    [Fact]
    public async Task ASendTheOtherPagesCouldNotBeToldOf_IsStillStarted()
    {
        _sender.Setup(s => s.SendToGroupAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("the backplane is down"));
        var fran = HubFor(new SignedInCaller());

        (await SendAsync(fran, "first", "c-1")).Outcome.ShouldBe(SendOutcome.Started);
        (await SendAsync(fran, "second", "c-2")).Outcome.ShouldBe(SendOutcome.Queued);
    }

    // An installed page takes its drawn message off on RefusedSend, and gives the words back.
    [Fact]
    public async Task AnInstalledPagesSend_RefusedAsItOpenedTheStream_IsToldItWasNeverTaken()
    {
        var fran = HubFor(new SignedInCaller());
        _accounts.SignOut("session-1");

        var wire = Read(fran.SendMessage(TopicId, "hola", "c-1", null, null, CancellationToken.None));

        await wire.Ended;
        var refusal = wire.Chunks().ShouldHaveSingleItem();
        refusal.RefusedSend.ShouldBeTrue();
        refusal.Error.ShouldBe(TopicRefusals.SignedOut);
    }

    private void GivenACutOffReply()
    {
        var cut = new ChatMessage(ChatRole.Assistant, "Once upon ");
        cut.MarkInterrupted();
        _store.Setup(s => s.GetMessagesAsync(new AgentKey(ConversationId, "jack").ToString()))
            .ReturnsAsync([new ChatMessage(ChatRole.User, "a story"), cut]);
    }
}
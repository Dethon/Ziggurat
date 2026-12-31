using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Monitor;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// An approval is the asker's: put where the turn asked it, offered on the person's other channels,
// settled by the first answer, and every channel that did not answer told who did.
public class ApprovalRelayTests
{
    private static readonly Account _fran = new("home", "fran");

    private static readonly IReadOnlyList<ToolApprovalRequest> _buy =
        [new ToolApprovalRequest("msg-1", "mcp__shop__buy", new Dictionary<string, object?>())];

    private readonly ArmedClock _clock = new();

    private ApprovalRelay Relay(ApprovalChannel anchor, params ApprovalChannel[] others) =>
        new(anchor, [anchor, .. others], NullLogger.Instance, _clock);

    private static ConversationContext PersonsTurn(string channel, Account? account) =>
        new("jonas", "1:2", account?.UserId ?? "household", new ReplyTarget(channel, "1:2"),
            Principal: new Principal(channel, account?.UserId ?? "household", account));

    private static ApprovalAsk Ask(ConversationContext? turn) => ApprovalAsk.For("1:2", _buy, turn);

    [Fact]
    public async Task TheAskersTelegramAnswer_SettlesAVoiceAskedApproval_AndTheOthersAreToldAnsweredElsewhere()
    {
        var voice = new ApprovalChannel("voice");
        var telegram = new ApprovalChannel("telegram");
        var webchat = new ApprovalChannel("signalr");
        var ask = Ask(PersonsTurn("voice", _fran));

        var answered = Relay(voice, telegram, webchat).RequestApprovalAsync(ask, CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1 && webchat.Offered.Count == 1, "the offers to go out");
        telegram.Answer(ToolApprovalResult.Approved);

        (await answered).ShouldBe(ToolApprovalResult.Approved);
        await Eventually.Until(() => voice.Settled.Count == 1 && webchat.Settled.Count == 1, "the others to be settled");
        voice.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.Approved));
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.Approved));
        telegram.Settled.ShouldBeEmpty();
        // The prompt still being spoken stops asking: its call is called off.
        await Eventually.Until(() => voice.CalledOff, "the voice prompt to stop asking");
    }

    // The channel that asked is a household's own, and its tunnel is paused: it answers nothing, and it
    // cannot be told until it is back. The turn has its answer, and the other channels are told, at once.
    [Fact]
    public async Task AnAnswerElsewhere_ReachesTheTurnAtOnce_ThoughTheAnchorIsPaused()
    {
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var voice = new ApprovalChannel("voice") { Settling = back.Task };
        var telegram = new ApprovalChannel("telegram");
        var webchat = new ApprovalChannel("signalr");
        var asking = Relay(voice, telegram, webchat)
            .RequestApprovalAsync(Ask(PersonsTurn("voice", _fran)), CancellationToken.None);

        telegram.Answer(ToolApprovalResult.Approved);

        (await asking.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(ToolApprovalResult.Approved);
        await Eventually.Until(() => webchat.Settled.Count == 1, "the others are told");
        voice.Settled.ShouldBeEmpty();
        back.SetResult();
        await Eventually.Until(() => voice.Settled.Count == 1, "and the anchor once it is back");
    }

    [Fact]
    public async Task TheOffers_NameTheAskerAndTheQuestion_AndTheAnchorIsAskedIt()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");
        var ask = Ask(PersonsTurn("signalr", _fran));

        _ = Relay(webchat, telegram).RequestApprovalAsync(ask, CancellationToken.None);

        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        webchat.Asked.ShouldHaveSingleItem().ShouldBe(ask);
        webchat.Offered.ShouldBeEmpty();
        var offered = telegram.Offered.ShouldHaveSingleItem();
        offered.ShouldBe(ask);
        offered.Asker.ShouldBe(_fran);
    }

    // A conversation opened at a satellite and gone on with in the chat: its relay is built once, by the first
    // turn, and a later one is its own channel's. A file was refused as if a speaker had to show it, a question
    // asked of the speaker, and the approval read out at one.
    [Fact]
    public async Task ALaterTurnOnAnotherChannel_IsAskedAndShownWhereThatTurnDelivers()
    {
        var voice = new ApprovalChannel("voice") { AttachOnly = true };
        var webchat = new ApprovalChannel("signalr") { TakesFiles = true };
        var relay = Relay(voice, webchat);
        var spoken = PersonsTurn("voice", _fran);
        var typed = PersonsTurn("signalr", _fran);

        (await relay.TakesFilesAsync(spoken, CancellationToken.None)).ShouldBeFalse();
        (await relay.TakesFilesAsync(typed, CancellationToken.None)).ShouldBeTrue();
        (await relay.AskQuestionAsync(QuestionAsk.For("1:2", "Which?", [], typed), CancellationToken.None)).ShouldBe("plum");
        (webchat.QuestionsAsked, voice.QuestionsAsked).ShouldBe((1, 0));
        _ = relay.RequestApprovalAsync(Ask(typed), CancellationToken.None);
        await Eventually.Until(() => webchat.Asked.Count == 1 && voice.Offered.Count == 1, "the chat to be asked");
        (webchat.Offered.Count, voice.Asked.Count).ShouldBe((0, 0));
    }

    // The voice guest is nobody, and a fire nobody stamped acts for nobody: there is no person to
    // find elsewhere, so the question stays where the turn asked it, under that channel's own rule.
    [Fact]
    public async Task AnApprovalActingForNobody_IsAskedWhereTheTurnAskedItAlone()
    {
        var voice = new ApprovalChannel("voice");
        var telegram = new ApprovalChannel("telegram");

        var answered = Relay(voice, telegram).RequestApprovalAsync(Ask(PersonsTurn("voice", null)), CancellationToken.None);
        await Eventually.Until(() => voice.Asked.Count == 1, "the anchor to be asked");
        voice.Answer(ToolApprovalResult.Rejected);

        (await answered).ShouldBe(ToolApprovalResult.Rejected);
        await Eventually.Settle();
        telegram.Offered.ShouldBeEmpty();
        telegram.Settled.ShouldBeEmpty();
    }

    // Where the turn asked is authoritative about ending the question: its answer, its refusal and
    // its time-out all settle every offer.
    [Fact]
    public async Task TheAnchorsAnswer_SettlesEveryOffer()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");
        var ask = Ask(PersonsTurn("signalr", _fran));

        var answered = Relay(webchat, telegram).RequestApprovalAsync(ask, CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        webchat.Answer(ToolApprovalResult.Rejected);

        (await answered).ShouldBe(ToolApprovalResult.Rejected);
        await Eventually.Until(() => telegram.Settled.Count == 1, "the offer to be settled");
        telegram.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.Rejected));
        await Eventually.Until(() => telegram.CalledOff, "the offer to be called off");
    }

    // An offer that is not answered — a channel that cannot reach the person, or one that failed —
    // never ends the question: the person may still answer where they were asked.
    [Fact]
    public async Task AnOfferThatCannotReachThePerson_LeavesTheQuestionOpen()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");
        var failing = new ApprovalChannel("broken") { OfferFailure = new InvalidOperationException("down") };

        var answered = Relay(webchat, telegram, failing)
            .RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        telegram.Answer(null);

        await Eventually.Settle();
        answered.IsCompleted.ShouldBeFalse();
        webchat.Answer(ToolApprovalResult.Approved);
        (await answered).ShouldBe(ToolApprovalResult.Approved);
    }

    // Channels that cannot show the question — not connected, or offering no approval tool — answer
    // at once, and an async method answering null at once hands back the runtime's one cached task:
    // the relay must tell them apart by channel, not by task, or the question fails instead of
    // waiting for the person where they were asked.
    [Fact]
    public async Task TwoOffersAnsweredAtOnce_LeaveTheQuestionToTheAnchor()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram") { NotConnected = true };
        var voice = new ApprovalChannel("voice") { NotConnected = true };

        var answered = Relay(webchat, telegram, voice)
            .RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), CancellationToken.None);
        await Eventually.Until(() => webchat.Asked.Count == 1, "the anchor to be asked");
        await Eventually.Settle();
        answered.IsCompleted.ShouldBeFalse();
        webchat.Answer(ToolApprovalResult.Approved);

        (await answered).ShouldBe(ToolApprovalResult.Approved);
    }

    // A question the anchor could not show anyone — no live session, no satellite — is not a
    // refusal while the person can be reached elsewhere; they are given a while to answer there.
    [Fact]
    public async Task AQuestionTheAnchorCouldNotShow_IsLeftToTheOffers()
    {
        var voice = new ApprovalChannel("voice");
        var telegram = new ApprovalChannel("telegram");
        var ask = Ask(PersonsTurn("voice", _fran));

        var answered = Relay(voice, telegram).RequestApprovalAsync(ask, CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        voice.Answer(null);
        await _clock.WaitUntilArmedAsync(ApprovalRelay.UnshownWindow);
        telegram.Answer(ToolApprovalResult.ApprovedAndRemember);

        (await answered).ShouldBe(ToolApprovalResult.ApprovedAndRemember);
    }

    // A channel that drops while the model's own question waits has not answered it: the turn goes on
    // unanswered, where a thrown call would end it.
    [Fact]
    public async Task TheModelsQuestion_OnAChannelThatFails_IsNobodyAnswering()
    {
        var ask = QuestionAsk.For("1:2", "Which jam?", [], PersonsTurn("signalr", null));

        (await Relay(new ApprovalChannel("signalr")).AskQuestionAsync(ask, CancellationToken.None)).ShouldBe("plum");
        (await Relay(new ApprovalChannel("signalr") { QuestionFailure = new HttpRequestException("gone") })
            .AskQuestionAsync(ask, CancellationToken.None)).ShouldBeNull();
    }

    // Somebody speaking to a satellite is not looking at a screen: their turn puts no question anywhere,
    // even where its conversation is one the chat draws. Speaking in the chat is the chat's own turn.
    [Fact]
    public async Task TheModelsQuestion_OnATurnSpokenToASatellite_IsPutToNobody()
    {
        var webchat = new ApprovalChannel("signalr");
        var voice = new ApprovalChannel("voice") { AttachOnly = true };
        var relay = Relay(webchat, voice);

        (await relay.AskQuestionAsync(
            QuestionAsk.For("1:2", "Which jam?", [], PersonsTurn("voice", _fran)), CancellationToken.None)).ShouldBeNull();
        webchat.QuestionsAsked.ShouldBe(0);

        (await relay.AskQuestionAsync(
            QuestionAsk.For("1:2", "Which jam?", [], PersonsTurn("signalr", _fran)), CancellationToken.None)).ShouldBe("plum");
    }

    // As an approval's yes: the answer is its asker's word only while the agent still acts for them. A
    // channel may hold who a sender is for minutes, so a member disabled since could still answer there.
    [Theory]
    [InlineData(AccountStanding.Active, false, "plum")]
    [InlineData(AccountStanding.Disabled, false, null)]
    [InlineData(AccountStanding.Active, true, null)]
    public async Task TheModelsQuestion_IsAnsweredOnlyByAnAskerStillInGoodStanding(
        AccountStanding now, bool unreadable, string? answer)
    {
        var standing = new Standing { Now = now, Unreadable = unreadable };

        (await Watched(standing, new ApprovalChannel("signalr")).AskQuestionAsync(
            QuestionAsk.For("1:2", "Which jam?", [], PersonsTurn("signalr", _fran)), CancellationToken.None)).ShouldBe(answer);
    }

    [Fact]
    public async Task TheModelsQuestion_WhoseTurnIsStopped_IsCancelled()
    {
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        var relay = Relay(new ApprovalChannel("signalr") { QuestionFailure = new OperationCanceledException(stopped.Token) });

        await Should.ThrowAsync<OperationCanceledException>(() => relay.AskQuestionAsync(
            QuestionAsk.For("1:2", "Which jam?", [], PersonsTurn("signalr", null)), stopped.Token));
    }

    [Fact]
    public async Task AQuestionNobodyAnswersAnywhere_IsRefusedOnceItsWindowIsOver()
    {
        var voice = new ApprovalChannel("voice");
        var telegram = new ApprovalChannel("telegram");

        var answered = Relay(voice, telegram).RequestApprovalAsync(Ask(PersonsTurn("voice", _fran)), CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        voice.Answer(null);
        await _clock.AdvancePastAsync(ApprovalRelay.UnshownWindow);

        (await answered).ShouldBe(ToolApprovalResult.Rejected);
        await Eventually.Until(() => telegram.CalledOff, "the offer to be called off");
        telegram.Settled.ShouldBeEmpty();
    }

    [Fact]
    public async Task AQuestionNobodyCouldBeShown_IsRefused()
    {
        var voice = new ApprovalChannel("voice");
        var telegram = new ApprovalChannel("telegram");

        var answered = Relay(voice, telegram).RequestApprovalAsync(Ask(PersonsTurn("voice", _fran)), CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        voice.Answer(null);
        telegram.Answer(null);

        (await answered).ShouldBe(ToolApprovalResult.Rejected);
    }

    // The agent's connection to the channel was replaced while the question waited, which ends its call cancelled
    // though nobody stopped anything. Read as the person's no, it ended the turn.
    [Fact]
    public async Task AnAnchorWhoseConnectionIsReplaced_FailsTheCall_WhereNobodyAnswersElsewhere()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");

        var answered = Relay(webchat, telegram).RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        webchat.Drop();
        await _clock.AdvancePastAsync(ApprovalRelay.UnshownWindow);

        (await Should.ThrowAsync<InvalidOperationException>(answered)).Message.ShouldContain("signalr");
        telegram.CalledOff.ShouldBeTrue();
    }

    [Fact]
    public async Task AnAnchorWhoseConnectionIsReplaced_LeavesTheQuestionToTheOffers()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");

        var answered = Relay(webchat, telegram).RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        webchat.Drop();
        await _clock.WaitUntilArmedAsync(ApprovalRelay.UnshownWindow);
        telegram.Answer(ToolApprovalResult.Approved);

        (await answered).ShouldBe(ToolApprovalResult.Approved);
    }

    // A turn acting for nobody has nobody to find elsewhere, so its call fails at once, and as a failure: a
    // cancellation is what a stopped turn throws.
    [Fact]
    public async Task AnAnchorWhoseConnectionIsReplaced_FailsTheCallOfATurnActingForNobody()
    {
        var voice = new ApprovalChannel("voice");

        var answered = Relay(voice).RequestApprovalAsync(Ask(PersonsTurn("voice", null)), CancellationToken.None);
        voice.Drop();

        (await Should.ThrowAsync<InvalidOperationException>(answered)).Message.ShouldContain("voice");
    }

    // Stopping the turn stops the question everywhere, the way it always stopped it where it was asked.
    [Fact]
    public async Task StoppingTheTurn_CallsTheQuestionOffEverywhere()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");
        using var turn = new CancellationTokenSource();

        var answered = Relay(webchat, telegram).RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), turn.Token);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        await turn.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(answered);
        webchat.CalledOff.ShouldBeTrue();
        telegram.CalledOff.ShouldBeTrue();
    }

    // A member disabled while their question waits: nobody can answer it any more — their sessions
    // ended and their phones stopped hearing — and the agent acts for them no longer, so it is
    // refused everywhere it is showing rather than holding the turn until they are re-enabled.
    [Fact]
    public async Task AnAskerDisabledWhileTheQuestionWaits_IsRefusedEverywhere()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");
        var standing = new Standing();
        var ask = Ask(PersonsTurn("signalr", _fran));

        var answered = Watched(standing, webchat, telegram).RequestApprovalAsync(ask, CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        await _clock.AdvancePastAsync(ApprovalRelay.StandingCheck);
        answered.IsCompleted.ShouldBeFalse("an asker in good standing keeps their question");
        standing.Now = AccountStanding.Disabled;
        await _clock.AdvancePastAsync(ApprovalRelay.StandingCheck, previously: 1);

        (await answered).ShouldBe(ToolApprovalResult.Rejected);
        await Eventually.Until(() => webchat.Settled.Count == 1 && telegram.Settled.Count == 1, "every channel to be settled");
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.Rejected));
        telegram.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.Rejected));
    }

    // A standing that cannot be read while the question waits refuses nothing: an outage is not a
    // disabling, and the person may still answer.
    [Fact]
    public async Task AnUnreadableStandingWhileTheQuestionWaits_LeavesItOpen()
    {
        var webchat = new ApprovalChannel("signalr");
        var standing = new Standing { Unreadable = true };

        var answered = Watched(standing, webchat).RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), CancellationToken.None);
        await Eventually.Until(() => webchat.Asked.Count == 1, "the anchor to be asked");
        await _clock.AdvancePastAsync(ApprovalRelay.StandingCheck);
        await Eventually.Settle();

        answered.IsCompleted.ShouldBeFalse();
        standing.Unreadable = false;
        webchat.Answer(ToolApprovalResult.Approved);
        (await answered).ShouldBe(ToolApprovalResult.Approved);
    }

    // An answer that approves is the asker's word only while they are still somebody the agent acts
    // for: a channel can hold who a sender is for minutes (Telegram's link cache), so a member disabled
    // since could still tap approve there. That, and an answer whose asker cannot be checked, refuses.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApprovalFromAnAskerNoLongerInGoodStanding_IsRefused(bool unreadable)
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");
        var standing = new Standing();
        var ask = Ask(PersonsTurn("signalr", _fran));

        var answered = Watched(standing, webchat, telegram).RequestApprovalAsync(ask, CancellationToken.None);
        await Eventually.Until(() => telegram.Offered.Count == 1, "the offer to go out");
        (standing.Now, standing.Unreadable) = (AccountStanding.Disabled, unreadable);
        telegram.Answer(ToolApprovalResult.Approved);

        (await answered).ShouldBe(ToolApprovalResult.Rejected);
        await Eventually.Until(() => webchat.Settled.Count == 1, "the anchor to be settled");
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.Rejected));
    }

    // A refusal needs nobody's standing: it is let through as it was given.
    [Fact]
    public async Task ARefusalFromAnAskerDisabledSince_IsARefusal()
    {
        var webchat = new ApprovalChannel("signalr");
        var standing = new Standing { Now = AccountStanding.Disabled };

        var answered = Watched(standing, webchat).RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), CancellationToken.None);
        await Eventually.Until(() => webchat.Asked.Count == 1, "the anchor to be asked");
        webchat.Answer(ToolApprovalResult.Rejected);

        (await answered).ShouldBe(ToolApprovalResult.Rejected);
    }

    // The yes that waives: kept for its asker before the turn goes on, so the turn's next call is not asked.
    [Fact]
    public async Task ApprovingForTheConversation_WaivesItForItsAskerAlone()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");
        var waivers = new InMemoryApprovalWaivers();
        var ask = Ask(PersonsTurn("signalr", _fran));
        var relay = Waiving(waivers, webchat, telegram);

        var answered = relay.RequestApprovalAsync(ask, CancellationToken.None);
        telegram.Answer(ToolApprovalResult.ApprovedForConversation);

        (await answered).ShouldBe(ToolApprovalResult.ApprovedForConversation);
        waivers.Kept.ShouldBe([("1:2", _fran)]);
        (await relay.AreApprovalsWaivedAsync("1:2", PersonsTurn("signalr", _fran), CancellationToken.None)).ShouldBeTrue();
        (await relay.AreApprovalsWaivedAsync("1:2", PersonsTurn("signalr", new Account("home", "laura")), CancellationToken.None))
            .ShouldBeFalse();
        (await relay.AreApprovalsWaivedAsync("1:2", PersonsTurn("signalr", null), CancellationToken.None)).ShouldBeFalse();
        await Eventually.Until(() => webchat.Settled.Count == 1, "the anchor to be told");
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.ApprovedForConversation));
    }

    // A waiver is let through as any yes is: only from somebody the agent still acts for.
    [Fact]
    public async Task AWaiverFromAnAskerDisabledSince_IsRefused_AndNotKept()
    {
        var webchat = new ApprovalChannel("signalr");
        var waivers = new InMemoryApprovalWaivers();
        var standing = new Standing();

        var answered = Waiving(waivers, standing, webchat)
            .RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), CancellationToken.None);
        standing.Now = AccountStanding.Disabled;
        webchat.Answer(ToolApprovalResult.ApprovedForConversation);

        (await answered).ShouldBe(ToolApprovalResult.Rejected);
        waivers.Kept.ShouldBeEmpty();
    }

    // The store being away costs the waiver, never the yes it came with; and a waiver that cannot be read is
    // none, so the person is asked.
    [Fact]
    public async Task WithTheWaiversAway_TheCallIsStillApproved_AndTheNextIsAsked()
    {
        var webchat = new ApprovalChannel("signalr");
        var waivers = new InMemoryApprovalWaivers { Away = true };
        var relay = Waiving(waivers, webchat);

        var answered = relay.RequestApprovalAsync(Ask(PersonsTurn("signalr", _fran)), CancellationToken.None);
        webchat.Answer(ToolApprovalResult.ApprovedForConversation);

        (await answered).ShouldBe(ToolApprovalResult.ApprovedForConversation);
        (await relay.AreApprovalsWaivedAsync("1:2", PersonsTurn("signalr", _fran), CancellationToken.None)).ShouldBeFalse();
    }

    // Waived from the menu, from Telegram, or on another card of the same message: a question already waiting
    // is let through and taken down everywhere, rather than asked of somebody who said not to ask.
    [Fact]
    public async Task AWaiverGivenWhileAQuestionWaits_LetsItThrough_AndTakesItDownEverywhere()
    {
        var webchat = new ApprovalChannel("signalr");
        var telegram = new ApprovalChannel("telegram");
        var waivers = new InMemoryApprovalWaivers { Away = true };
        var ask = Ask(PersonsTurn("signalr", _fran));

        var answered = Waiving(waivers, webchat, telegram).RequestApprovalAsync(ask, CancellationToken.None);
        // A read that fails while it waits says nothing: the question stays.
        await _clock.AdvancePastAsync(ApprovalRelay.WaiverCheck);
        await _clock.WaitForLiveAsync(ApprovalRelay.WaiverCheck);
        answered.IsCompleted.ShouldBeFalse();
        waivers.Away = false;
        await waivers.SetAsync("1:2", _fran, waived: true, CancellationToken.None);
        await _clock.AdvancePastLiveAsync(ApprovalRelay.WaiverCheck, ApprovalRelay.WaiverCheck);

        (await answered).ShouldBe(ToolApprovalResult.AutoApproved);
        await Eventually.Until(() => webchat.Settled.Count == 1 && telegram.Settled.Count == 1, "every channel to be told");
        webchat.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.AutoApproved));
        telegram.Settled.ShouldHaveSingleItem().ShouldBe((ask.ApprovalId, ToolApprovalResult.AutoApproved));
    }

    // Acting as the person on a site is asked about whatever they waived (user's decision, 2026-12-28), and so is a
    // call they are asked about each time; a turn acting for nobody has nobody whose waiver it could be.
    [Theory]
    [InlineData(ExecScreenCodes.AsPerson)]
    [InlineData(ExecScreenCodes.EachTime)]
    public async Task AWaiver_NeverAnswersACallAskedAboutAllTheSame(string screen)
    {
        var webchat = new ApprovalChannel("signalr");
        var waivers = new InMemoryApprovalWaivers();
        await waivers.SetAsync("1:2", _fran, waived: true, CancellationToken.None);
        var asked = ApprovalAsk.For("1:2", [_buy[0] with { Screen = [screen] }], PersonsTurn("signalr", _fran));

        var answered = Waiving(waivers, webchat).RequestApprovalAsync(asked, CancellationToken.None);
        await Eventually.Until(() => webchat.Asked.Count == 1, "the anchor to be asked");
        await Eventually.Settle();

        _clock.IsLive(ApprovalRelay.WaiverCheck).ShouldBeFalse();
        answered.IsCompleted.ShouldBeFalse();
        webchat.Answer(ToolApprovalResult.Approved);
        (await answered).ShouldBe(ToolApprovalResult.Approved);
    }

    // No channel offers to waive from such a question, but a page or a message from before it knew the code does: a
    // yes to the call, and to nothing after it.
    [Theory]
    [InlineData(null, true)]
    [InlineData(ExecScreenCodes.EachTime, false)]
    [InlineData(ExecScreenCodes.AsPerson, false)]
    public async Task AYesForTheConversation_WaivesNothing_FromAQuestionNoWaiverAnswers(string? screen, bool waives)
    {
        var webchat = new ApprovalChannel("signalr");
        var waivers = new InMemoryApprovalWaivers();
        var asked = ApprovalAsk.For(
            "1:2", [_buy[0] with { Screen = screen is null ? null : [screen] }], PersonsTurn("signalr", _fran));
        webchat.Answer(ToolApprovalResult.ApprovedForConversation);

        var result = await Waiving(waivers, webchat).RequestApprovalAsync(asked, CancellationToken.None);

        result.LetsThrough().ShouldBeTrue();
        (await waivers.IsWaivedAsync("1:2", _fran, CancellationToken.None)).ShouldBe(waives);
    }

    private ApprovalRelay Waiving(InMemoryApprovalWaivers waivers, ApprovalChannel anchor, params ApprovalChannel[] others) =>
        new(anchor, [anchor, .. others], NullLogger.Instance, _clock, waivers: waivers);

    private ApprovalRelay Waiving(InMemoryApprovalWaivers waivers, Standing standing, ApprovalChannel anchor) =>
        new(anchor, [anchor], NullLogger.Instance, _clock, standing, waivers);

    private ApprovalRelay Watched(Standing standing, ApprovalChannel anchor, params ApprovalChannel[] others) =>
        new(anchor, [anchor, .. others], NullLogger.Instance, _clock, standing);

    private sealed class Standing : IAccountStanding
    {
        public AccountStanding Now { get; set; } = AccountStanding.Active;

        public bool Unreadable { get; set; }

        public Task<AccountStanding> StandingAsync(Account account, CancellationToken ct) =>
            Unreadable ? Task.FromException<AccountStanding>(AccountsAway.Failure()) : Task.FromResult(Now);
    }
}

// A channel whose answer the test gives, recording what it was asked, offered and told.
internal sealed class ApprovalChannel(string channelId) : IChannelConnection
{
    private readonly TaskCompletionSource<ToolApprovalResult?> _answer =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Lock _gate = new();
    private readonly List<ApprovalAsk> _asked = [];
    private readonly List<ApprovalAsk> _offered = [];
    private readonly List<(string, ToolApprovalResult)> _settled = [];
    private readonly List<CancellationToken> _waits = [];

    public Exception? OfferFailure { get; init; }

    public Exception? QuestionFailure { get; init; }

    public int QuestionsAsked { get; private set; }

    public Task<string?> AskQuestionAsync(QuestionAsk ask, CancellationToken ct)
    {
        QuestionsAsked++;
        return QuestionFailure is { } failure ? Task.FromException<string?>(failure) : Task.FromResult<string?>("plum");
    }

    // Answers an offer as McpChannelConnection does with no client: null, before anything is awaited.
    public bool NotConnected { get; init; }

    public string ChannelId => channelId;
    public bool AttachOnly { get; init; }
    public bool TakesFiles { get; init; }
    public Task<bool> TakesFilesAsync(CancellationToken ct) => Task.FromResult(TakesFiles);
    public bool HostsReviewCopies => false;
    public bool ShowsReasoning => true;
    public bool ShowsToolCalls => false;

    public bool ShowsToolResults => false;

    public bool IsConnected => true;
    public IAsyncEnumerable<ChannelMessage> Messages => AsyncEnumerable.Empty<ChannelMessage>();

    public IReadOnlyList<ApprovalAsk> Asked => Snapshot(_asked);
    public IReadOnlyList<ApprovalAsk> Offered => Snapshot(_offered);
    public IReadOnlyList<(string ApprovalId, ToolApprovalResult Result)> Settled => Snapshot(_settled);
    // Called off is the token a wait was handed being cancelled, read off the token itself. A flag set
    // by a callback registered on it raced the wait's own: cancellation runs the later registration
    // first, the wait it ends disposed the flag's registration on the way out, and under load the
    // flag's callback was unregistered before it ran.
    public bool CalledOff => Snapshot(_waits).Any(ct => ct.IsCancellationRequested);

    public void Answer(ToolApprovalResult? result) => _answer.TrySetResult(result);

    // How a call under way ends when the client that made it is let go: cancelled, with no token of the caller's.
    public void Drop() => _answer.TrySetCanceled();

    public Task<ToolApprovalResult?> AskApprovalAsync(ApprovalAsk ask, CancellationToken ct) =>
        WaitAsync(_asked, ask, ct);

    public Task<ToolApprovalResult?> OfferApprovalAsync(ApprovalAsk ask, CancellationToken ct) =>
        NotConnected ? NotOfferedAsync()
        : OfferFailure is null ? WaitAsync(_offered, ask, ct) : Task.FromException<ToolApprovalResult?>(OfferFailure);

#pragma warning disable CS1998 // answers before awaiting anything, as the real connection does
    private static async Task<ToolApprovalResult?> NotOfferedAsync() => null;
#pragma warning restore CS1998

    // Until when telling it waits, as a channel whose tunnel is paused does.
    public Task Settling { get; init; } = Task.CompletedTask;

    public async Task SettleApprovalAsync(string approvalId, ToolApprovalResult result, CancellationToken ct)
    {
        await Settling;
        lock (_gate)
        {
            _settled.Add((approvalId, result));
        }
    }

    private async Task<ToolApprovalResult?> WaitAsync(List<ApprovalAsk> into, ApprovalAsk ask, CancellationToken ct)
    {
        lock (_gate)
        {
            into.Add(ask);
            _waits.Add(ct);
        }

        return await _answer.Task.WaitAsync(ct);
    }

    private IReadOnlyList<T> Snapshot<T>(List<T> list)
    {
        lock (_gate)
        {
            return [.. list];
        }
    }

    public Task<ReplyReceipt> SendReplyAsync(SendReplyParams reply, CancellationToken ct) => Task.FromResult(ReplyReceipt.None);

    public Task<byte[]?> FetchAttachmentAsync(string attachmentId, ConversationContext? turn, CancellationToken ct) =>
        Task.FromResult<byte[]?>(null);

    public Task<bool> StoreAttachmentAsync(
        string conversationId, AttachmentReference attachment, byte[] bytes, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<string?> CreateConversationAsync(
        string agentId, string topicName, string sender, string? initialPrompt, string? address,
        string? existingConversationId, Principal? principal, bool group, string? turnKey, CancellationToken ct) =>
        Task.FromResult<string?>(null);
}
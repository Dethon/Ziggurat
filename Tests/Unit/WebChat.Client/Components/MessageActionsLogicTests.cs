using Domain.DTOs.WebChat;
using Shouldly;
using WebChat.Client.Components.Chat;
using WebChat.Client.Models;

namespace Tests.Unit.WebChat.Client.Components;

// Which actions a bubble's menu offers: none while a reply streams or before the message is stored, and
// only what the hub would allow on this topic for this person.
public class MessageActionsLogicTests
{
    private static readonly ChatMessageModel _stored = new() { Role = "user", Content = "hola", EntryId = "e1" };

    private static readonly ChatMessageModel _reply = new() { Role = "assistant", Content = "buenas", EntryId = "e2" };

    [Fact]
    public void AStoredMessage_InATopicThePersonMayRewrite_OffersEditAndDelete()
    {
        var actions = MessageActionsLogic.For(_stored, new MessageActionContext(Streaming: false, MayRewrite: true));

        actions.ShouldContain(MessageActionKind.Delete);
        actions.ShouldContain(MessageActionKind.Edit);
    }

    [Fact]
    public void WhileAReplyStreams_NothingIsOffered() =>
        MessageActionsLogic.For(_stored, new MessageActionContext(Streaming: true, MayRewrite: true)).ShouldBeEmpty();

    [Fact]
    public void AMessageNotStoredYet_OffersNothing() =>
        MessageActionsLogic.For(_stored with { EntryId = null }, new MessageActionContext(false, true)).ShouldBeEmpty();

    [Fact]
    public void AReply_OffersEdit() =>
        MessageActionsLogic.For(_stored with { Role = "assistant" }, new MessageActionContext(false, true))
            .ShouldContain(MessageActionKind.Edit);

    [Fact]
    public void AnError_OffersNoEdit() =>
        MessageActionsLogic.For(_stored with { Role = "assistant", IsError = true }, new MessageActionContext(false, true))
            .ShouldNotContain(MessageActionKind.Edit);

    // Gone on from one of its calls, what a reply did after it is put aside, and what tools did then is not undone:
    // asked about first, as is taking later messages off the page. A call only words or an error followed has nothing
    // of the kind after it.
    [Fact]
    public void GoingOnFromACall_IsAskedAboutFirst_WhereToolsRanOrSomebodySpokeAfterIt()
    {
        ActivityStep call(string id) => new(ActivityKind.Tool, Tool: new ToolCallStep { CallId = id, Name = "print" });
        var reply = _reply with { Activity = [call("c1"), new ActivityStep(ActivityKind.Words, "so"), call("c2")] };
        var error = new ChatMessageModel { Role = "assistant", Content = "network down", IsError = true };

        MessageActionsLogic.AsksBeforeGoingOnFrom([reply, error], 0, "c1").ShouldBeTrue();
        MessageActionsLogic.AsksBeforeGoingOnFrom([reply, error], 0, "c2").ShouldBeFalse();
        MessageActionsLogic.AsksBeforeGoingOnFrom([reply, _stored], 0, "c2").ShouldBeTrue();
    }

    // Running a message again runs everything after it again: the tools every reply from there called.
    [Fact]
    public void ToolsFrom_AreEveryToolCalledFromThatMessageOn()
    {
        List<ChatMessageModel> messages =
        [
            new() { Role = "assistant", Content = "earlier", ToolsCalled = ["web_search"] },
            new() { Role = "user", Content = "hola", EntryId = "e1" },
            new() { Role = "assistant", Content = "set", ToolsCalled = ["timer_set"] },
            new() { Role = "user", Content = "again" },
            new() { Role = "assistant", Content = "printed", ToolsCalled = ["print", "timer_set"] }
        ];

        MessageActionsLogic.ToolsFrom(messages, 1).ShouldBe(["timer_set", "print"]);
    }

    [Fact]
    public void TheLastReply_OffersReroll_AndRerollOnAnotherModel()
    {
        var actions = MessageActionsLogic.For(_reply, new MessageActionContext(false, true, IsLastReply: true));

        actions.ShouldContain(MessageActionKind.Reroll);
        actions.ShouldContain(MessageActionKind.RerollWith);
    }

    [Fact]
    public void AnEarlierReply_OffersNoReroll() =>
        MessageActionsLogic.For(_reply, new MessageActionContext(false, true, IsLastReply: false))
            .ShouldNotContain(MessageActionKind.Reroll);

    // A failed turn has its Retry, which replaces it rather than keeping it as a version.
    [Fact]
    public void AFailedReply_OffersNoReroll() =>
        MessageActionsLogic.For(_reply with { IsError = true }, new MessageActionContext(false, true, IsLastReply: true))
            .ShouldNotContain(MessageActionKind.Reroll);

    // A topic read but not written in (another person's, seen through sees-all) or one another channel
    // goes on showing is not rewritten from here. Forking reads a conversation and writes nothing of it:
    // anyone who sees it may.
    [Fact]
    public void ATopicThePersonMayOnlyRead_OffersFork() =>
        MessageActionsLogic.For(_stored, new MessageActionContext(false, MayRewrite: false))
            .ShouldBe([MessageActionKind.Fork]);

    // Continue is a message sent like any other, so whoever may write in the topic may ask for it, on its
    // last reply when that was cut off.
    [Fact]
    public void ACutOffLastReply_OffersContinue_ToWhoeverMayWrite() =>
        MessageActionsLogic.For(_reply with { IsInterrupted = true },
                new MessageActionContext(false, MayRewrite: false, IsLast: true, MayContinue: true))
            .ShouldContain(MessageActionKind.Continue);

    // Stopped before anything of its turn was kept, the person's own message is where it was cut off.
    [Fact]
    public void AMessageNothingAnswered_OffersContinue_AndEndsTheConversationCutOff()
    {
        var unanswered = _stored with { IsInterrupted = true };

        MessageActionsLogic.For(unanswered, new MessageActionContext(false, MayRewrite: true, IsLast: true, MayContinue: true))
            .ShouldContain(MessageActionKind.Continue);
        MessageActionsLogic.EndsCutOff([_stored, _reply, unanswered]).ShouldBeTrue();
        MessageActionsLogic.EndsCutOff([_stored, _reply]).ShouldBeFalse();
    }

    // A reroll that was stopped leaves its "No reply" line under the message: the conversation still
    // ends on the turn that was cut off.
    [Fact]
    public void ANoReplyLineUnderACutOffMessage_StillEndsTheConversationCutOff() =>
        MessageActionsLogic.EndsCutOff(
                [_stored with { IsInterrupted = true }, new ChatMessageModel { Role = "assistant", NoReply = true }])
            .ShouldBeTrue();

    // A call a stopped turn was making is drawn until the conversation is read again, and kept
    // nowhere: under the message it never answered, the conversation still ends on that message.
    [Fact]
    public void WhatAStoppedTurnDrewAndDidNotKeep_IsNotWhereTheConversationEnds()
    {
        var unanswered = _stored with { IsInterrupted = true };
        var drawn = new ChatMessageModel { Role = "assistant", Activity = [new ActivityStep(ActivityKind.Tool)] };

        MessageActionsLogic.EndsCutOff([unanswered, drawn]).ShouldBeTrue();
        MessageActionsLogic.End([unanswered, drawn]).ShouldBe(0);

        // A message just sent is where it ends now, kept or not yet.
        MessageActionsLogic.EndsCutOff([unanswered, drawn, _stored with { EntryId = null }]).ShouldBeFalse();
    }

    // A turn a service started is nobody's to carry on from here.
    [Fact]
    public void AServicesMessageNothingAnswered_OffersNoContinue() =>
        MessageActionsLogic.EndsCutOff([_stored with { IsInterrupted = true, ResponseFormat = "meal-estimate" }]).ShouldBeFalse();

    [Fact]
    public void AReplyThatEnded_OffersNoContinue() =>
        MessageActionsLogic.For(_reply, new MessageActionContext(false, true, IsLastReply: true, IsLast: true, MayContinue: true))
            .ShouldNotContain(MessageActionKind.Continue);

    private static readonly ChatMessageModel[] _refusedThenAnswered =
    [
        new() { Role = "user", Content = "second", SenderId = "fran", CorrelationId = "c-2" },
        new() { Role = "assistant", Content = "This device was signed out", IsError = true },
        new() { Role = "user", Content = "first", SenderId = "marta" },
        new() { Role = "assistant", Content = "done", EntryId = "e9" }
    ];

    // A refusal drawn under the reader's own message stays that message's after another member's turn is
    // drawn below it, and Retry stays on it: it is no longer the last bubble, which was all Retry asked.
    [Fact]
    public void ARefusalUnderTheReadersOwnMessage_OffersRetry_ThoughAnotherTurnFollowsIt()
    {
        MessageActionsLogic.OffersRetry(_refusedThenAnswered, 1, streaming: false, me: "fran").ShouldBeTrue();
        MessageActionsLogic.RetriedAt(_refusedThenAnswered, 1, me: "fran").ShouldBe(_refusedThenAnswered[0]);
    }

    // Another member's refused message is theirs to send again, and nothing is retried while a reply streams.
    [Theory]
    [InlineData("marta", false)]
    [InlineData("fran", true)]
    public void ARefusalNotTheLast_OffersNoRetry_ToAnotherReader_OrWhileAReplyStreams(string me, bool streaming) =>
        MessageActionsLogic.OffersRetry(_refusedThenAnswered, 1, streaming, me).ShouldBeFalse();

    // The last bubble's failure keeps the Retry it always had, whoever's message it answers.
    [Fact]
    public void TheLastBubblesFailure_StillOffersRetry() =>
        MessageActionsLogic.OffersRetry(
            [new ChatMessageModel { Role = "user", Content = "hola", SenderId = "marta" },
             new ChatMessageModel { Role = "assistant", Content = "failed", IsError = true }],
            1, streaming: false, me: "fran").ShouldBeTrue();
}
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Messages;

namespace Tests.Unit.WebChat.Client.State;

// What the page shows of one conversation, as each thing that can reach it leaves it.
public sealed class PageConversationTests
{
    [Fact]
    public void AMessageSentFromThisPage_IsDrawnAsItsSenders()
    {
        var page = PageConversation.Nothing.Take(MessageSent.Of("topic-1", "Hello", "user-1", null));

        var message = page.Messages.ShouldHaveSingleItem();
        message.Role.ShouldBe("user");
        message.Content.ShouldBe("Hello");
        message.SenderId.ShouldBe("user-1");
    }

    [Fact]
    public void AMessageOffTheStream_IsKnownAsThisPagesOwn_ByTheIdItWasSentWith()
    {
        var sent = MessageSent.Of("topic-1", "Hello", "user-1", null);
        var page = PageConversation.Nothing.Take(sent);

        page.ShowsPersonsMessage(Said("Hello", sent.SentAs)).ShouldBeTrue();
        page.ShowsPersonsMessage(Said("Hello", "unknown-id")).ShouldBeFalse();
    }

    // The words are there already, loaded with the history, and are an earlier message: one this page queued is
    // known by its own id alone, and is drawn when the stream brings it.
    [Fact]
    public void AMessageThisPageQueued_SayingWhatALoadedOneSays_IsNotThatOne()
    {
        var queued = MessageQueued.Of("topic-1");
        var page = PageConversation.Nothing
            .Take(new MessagesLoaded("topic-1", [new ChatMessageModel { Role = "user", Content = "ok", SenderId = "user-1" }]))
            .Take(queued);

        page.ShowsPersonsMessage(Said("ok", queued.SentAs)).ShouldBeFalse();
        page.ShowsPersonsMessage(Said("ok", "another-device")).ShouldBeTrue();
        page.Take(new PersonsMessageStreamed("topic-1", Said("ok", queued.SentAs)))
            .ShowsPersonsMessage(Said("ok", queued.SentAs)).ShouldBeTrue();
    }

    // A page that holds nothing but the name of a send it queued has still to read the conversation.
    [Fact]
    public void AMessageQueued_DrawsNothing()
    {
        var page = PageConversation.Nothing.Take(MessageQueued.Of("topic-1"));

        page.IsDrawn.ShouldBeFalse();
        page.IsHeld.ShouldBeFalse();
    }

    // Two readers of one topic can both carry the same answer, and a wire that said an error can break off
    // with it too.
    [Fact]
    public void AFailureSaidTwice_IsDrawnOnce()
    {
        var page = PageConversation.Nothing
            .Take(MessageSent.Of("topic-1", "Hello", "user-1", null))
            .Take(new ReplyFailed("topic-1", "It failed", DateTimeOffset.UnixEpoch))
            .Take(new ReplyFailed("topic-1", "It failed", DateTimeOffset.UnixEpoch.AddSeconds(1)));

        page.Messages.Select(m => (m.Content, m.IsError)).ShouldBe([("Hello", false), ("It failed", true)]);
    }

    [Fact]
    public void AFailureOfOneSend_IsDrawnOnceUnderIt_WhateverWasDrawnAfter()
    {
        var sent = MessageSent.Of("topic-1", "Hello", "user-1", null);
        var refused = new ReplyFailed("topic-1", "Refused", DateTimeOffset.UnixEpoch, sent.SentAs);
        var page = PageConversation.Nothing
            .Take(sent)
            .Take(new PersonsMessageStreamed("topic-1", Said("Mine too", "another-device")))
            .Take(refused)
            .Take(refused);

        page.Messages.Select(m => m.Content).ShouldBe(["Hello", "Refused", "Mine too"]);
    }

    // The history holds a kept reply's calls as its steps, and the wire of its own send brings them again from
    // the first: only a call it does not hold is new.
    [Fact]
    public void AKeptReplysCalls_BroughtAgainByItsWire_AreNotDrawnTwice()
    {
        var kept = new ChatMessageModel
        {
            Role = "assistant", Content = "Done.", MessageId = "m1", EntryId = "e1", IsKept = true,
            Steps = [new TurnStep(Tool: TestTools.Call("c1").Merge(TestTools.Answer("c1")))]
        };
        var page = PageConversation.Nothing.Take(new MessagesLoaded("topic-1", [kept]));

        var again = page.Take(brought(TestTools.Call("c1"))).Take(brought(TestTools.Answer("c1")));
        var more = again.Take(brought(TestTools.Call("c2")));

        again.Messages.ShouldHaveSingleItem().ShouldBeSameAs(kept);
        more.Messages.ShouldHaveSingleItem().Tools!.Select(t => t.CallId).ShouldBe(["c2"]);

        static ReplyWritten brought(ToolCallStep call) =>
            new("topic-1", new ChatMessageModel { Role = "assistant", MessageId = "m1", Tools = [call] }, FromItsStart: true);
    }

    private static ChatMessageModel Said(string words, string sentAs) =>
        new() { Role = "user", Content = words, SenderId = "user-1", CorrelationId = sentAs };
}
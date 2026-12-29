using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// A side chat reads everything the conversation it was opened beside held, and shows none of it as its own.
public class SideChatLineTests
{
    private static readonly IReadOnlyList<ChatMessage> _main =
    [
        Message("u1", ChatRole.User), Calls("c1"), Results("c1"), Message("a1", ChatRole.Assistant),
        Message("u2", ChatRole.User), Calls("c2"), Results("c2")
    ];

    [Fact]
    public void ItBeginsAsTheMainChatsLine_UnderTheSameNames()
    {
        var line = SideChatLine.Of(_main);

        line.Select(m => (m.Role, m.Text, m.GetEntryId())).ShouldBe(_main.Select(m => (m.Role, m.Text, m.GetEntryId())));
        _main.ShouldAllBe(m => !m.IsInherited());
    }

    // The model never reads a failed turn, and the retry of it is the main chat's.
    [Fact]
    public void AFailedTurnOfTheMainChat_IsLeftOut() =>
        SideChatLine.Of([.. _main, FailedTurns.Failed(Message("u3", ChatRole.User)), FailedTurns.Failed(Message("sorry", ChatRole.Assistant))])
            .Select(m => m.GetEntryId()).ShouldBe(_main.Select(m => m.GetEntryId()));

    // The main chat's last turn ended on a result with no words, which stands for a reply where it is shown.
    [Fact]
    public void AReaderIsShownWhatWasSaidInItAlone()
    {
        var line = SideChatLine.Of(_main);

        Transcript.Shown(line).ShouldBeEmpty();
        Transcript.Shown([.. line, Message("aside", ChatRole.User), Calls("c3"), Results("c3")])
            .Select(m => m.Text).ShouldBe(["aside", ""]);
    }

    [Fact]
    public void AForkOfIt_IsAnOrdinaryConversation_ShownWhole()
    {
        var fork = HistoryFork.Of([.. SideChatLine.Of(_main), Message("aside", ChatRole.User), Message("answer", ChatRole.Assistant)], "answer")
            .ShouldNotBeNull();

        Transcript.Shown(fork.Messages).Select(m => m.Text).ShouldBe(["u1", "a1", "u2", "", "aside", "answer"]);
    }

    // What it was opened with is the main chat's, its files included: no page is shown its names, and one that sends
    // them anyway takes nothing off the line.
    [Fact]
    public void WhatItWasOpenedWith_IsNobodysToRewrite()
    {
        var line = new ConversationHistory(
            [.. SideChatLine.Of(_main), Message("aside", ChatRole.User), Message("answer", ChatRole.Assistant)],
            new Dictionary<string, SlotVersions>());

        HistoryRewrite[] refused =
        [
            new CutFrom("u1", "answer"), new PutAsideFrom("u2", "answer"), new PutAsideReply("u1", "answer"),
            new EditInPlace("u1", "other words", "answer")
        ];

        refused.Select(rewrite => HistoryRewrite.Apply(line, rewrite, DateTimeOffset.UnixEpoch))
            .ShouldAllBe(outcome => outcome is RewriteRefused);
        HistoryRewrite.Apply(line, new PutAsideFrom("aside", "answer"), DateTimeOffset.UnixEpoch)
            .ShouldBeOfType<Rewritten>().After.Messages.Count.ShouldBe(_main.Count);
    }

    // How far into the main chat it has read is what the news starts from: what it was opened with, then what its own
    // messages were told, each going on from the last.
    [Fact]
    public void ItHasRead_WhatItBeganWith_AndThenWhatItsMessagesWereTold()
    {
        var opened = SideChatLine.Of(_main);
        var asked = Told("aside", "a3");

        SideChatLine.ReadThrough([]).ShouldBeNull();
        SideChatLine.ReadThrough(opened).ShouldBe("c2-result");
        SideChatLine.ReadThrough([.. opened, Message("aside", ChatRole.User)]).ShouldBe("c2-result");
        SideChatLine.ReadThrough([.. opened, asked, Message("answer", ChatRole.Assistant)]).ShouldBe("a3");
        SideChatLine.ReadThrough([.. opened, asked, Told("unread", null)]).ShouldBe("a3");
    }

    // The model never read what a failed turn was told, and a message answered again is told all it was told before.
    [Fact]
    public void ItHasNotRead_WhatAFailedMessage_OrTheOneAnsweredAgain_WasTold()
    {
        var opened = SideChatLine.Of(_main);

        SideChatLine.ReadThrough([.. opened, FailedTurns.Failed(Told("failed", "a3"))]).ShouldBe("c2-result");
        SideChatLine.ReadThrough([.. opened, Told("first", "a3"), Told("again", "a4")], answeredAgain: "again").ShouldBe("a3");
    }

    // A fork of a side chat is an ordinary conversation, whose messages kept what they were told of another one.
    [Fact]
    public void WhatTheMainChatsOwnMessagesWereTold_IsNotItsOwn() =>
        SideChatLine.ReadThrough(SideChatLine.Of([Told("u1", "elsewhere"), Message("a1", ChatRole.Assistant)])).ShouldBe("a1");

    private static ChatMessage Told(string id, string? through)
    {
        var message = Message(id, ChatRole.User);
        message.SetSideChat(new SideChatNote(through, null, false));
        return message;
    }

    private static ChatMessage Message(string id, ChatRole role)
    {
        var message = new ChatMessage(role, id);
        message.SetEntryId(id);
        return message;
    }

    private static ChatMessage Calls(string id) => Named(new(ChatRole.Assistant, [new FunctionCallContent(id, "look")]), $"{id}-call");

    private static ChatMessage Results(string id) => Named(new(ChatRole.Tool, [new FunctionResultContent(id, "seen")]), $"{id}-result");

    private static ChatMessage Named(ChatMessage message, string id)
    {
        message.SetEntryId(id);
        return message;
    }
}
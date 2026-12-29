using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Agents.AI;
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

    // What it read of the main chat later goes with the messages it was read between.
    [Fact]
    public void WhatItReadOfTheMainChatLater_IsPutAsideWithWhatFollowedIt()
    {
        var line = new ConversationHistory(
            [
                .. SideChatLine.Of(_main), Message("aside", ChatRole.User), Message("answer", ChatRole.Assistant),
                .. SideChatLine.Of([Message("a2", ChatRole.Assistant)]), Message("more", ChatRole.User), Message("answer2", ChatRole.Assistant)
            ],
            new Dictionary<string, SlotVersions>());

        HistoryRewrite.Apply(line, new PutAsideFrom("aside", "answer2"), DateTimeOffset.UnixEpoch)
            .ShouldBeOfType<Rewritten>().After.Messages.Count.ShouldBe(_main.Count);
    }

    // The main chat's line goes on where the side chat's copy of it ends, so the provider's cached prompt does too.
    [Fact]
    public void ItsFirstMessage_ReadsWhatIsNewInTheMainChat_AsTheMainChatsOwn()
    {
        var since = SideChatLine.CatchUp(SideChatLine.Of(_main), [.. _main, Message("a2", ChatRole.Assistant)], null);

        since.Messages.Select(m => (m.Text, m.GetEntryId(), m.IsInherited(), m.IsMainChatsNews())).ShouldBe([("a2", "a2", true, false)]);
        since.Note.ShouldBe(new SideChatNote(ReadsMain: true));
    }

    [Fact]
    public void WithNothingNew_ThereIsNothingToRead() =>
        SideChatLine.CatchUp([.. SideChatLine.Of(_main), .. Aside("s1")], _main, null).Messages.ShouldBeEmpty();

    // After the side chat's own words, the host says whose what follows is.
    [Fact]
    public void ALaterMessage_ReadsWhatIsNewSince_UnderAHeading()
    {
        IReadOnlyList<ChatMessage> main = [.. _main, Message("a2", ChatRole.Assistant)];

        var since = SideChatLine.CatchUp([.. SideChatLine.Of(_main), .. Aside("s1")], main, null);

        since.Messages.Select(m => (m.Text, m.IsMainChatsNews())).ShouldBe([("", true), ("a2", false)]);
        since.Messages.ShouldAllBe(m => m.IsInherited() && m.GetEntryId() != null);
        SideChatLine.CatchUp([.. SideChatLine.Of(_main), .. Aside("s1"), .. since.Messages, .. Aside("s2")], main, null)
            .Messages.ShouldBeEmpty();
    }

    // Read as it runs, then further on, then kept: each step is read once, whatever became of the turn meanwhile.
    [Fact]
    public void AReplyBeingWritten_IsReadAStepAtATime_AndNeverTwice()
    {
        var turn = new TurnOnLine(_main, [new ChatMessage(ChatRole.User, "fix them")]);
        List<ChatMessage> side = [.. SideChatLine.Of(_main)];
        Round(turn, 1);
        turn.Stream(Update(ChatRole.Assistant, "m2", new TextContent("Now the second.")));

        var first = SideChatLine.CatchUp(side, _main, turn.SoFar());
        first.Messages.Select(Shape).ShouldBe(["fix them", "s1", "=s1"]);
        first.Note.ShouldBe(new SideChatNote(ReadsMain: true, Replying: true, UnderWay: "assistant: Now the second."));
        side.AddRange([.. first.Messages, .. Aside("a")]);

        Round(turn, 2);
        var second = SideChatLine.CatchUp(side, _main, turn.SoFar());
        second.Messages.Select(Shape).ShouldBe(["", "Now the second.+s2", "=s2"]);
        second.Note.ShouldBe(new SideChatNote(ReadsMain: true, Replying: true));
        side.AddRange([.. second.Messages, .. Aside("b")]);

        Round(turn, 3);
        var kept = turn.End(new TurnEnding.Stopped(), [], [_main[^1]], DateTimeOffset.UnixEpoch).ShouldBeOfType<TurnKept>().Append;
        var third = SideChatLine.CatchUp(side, [.. _main, .. kept], null);
        third.Messages.Select(Shape).ShouldBe(["", "s3", "=s3"]);
        third.Note.ShouldBe(new SideChatNote(ReadsMain: true));
    }

    // A long turn is summarised as it works, by the call its summary ends on: the side chat, which began with that
    // summary, reads the running turn through it as the main chat does. And its own could be written ahead of its answer.
    [Fact]
    public void ATurnSummarisedAsItWorks_IsReadThroughItsSummary()
    {
        var asked = new ChatMessage(ChatRole.User, "fix them");
        var turn = new TurnOnLine(_main, [asked]);
        Round(turn, 1);
        Round(turn, 2);
        var summary = ConversationCompaction.AfterCall("s1", "what was done");

        IReadOnlyList<ChatMessage> side =
            [.. SideChatLine.Of(_main), .. SideChatLine.CatchUp(SideChatLine.Of(_main), _main, turn.SoFar()).Messages, Message("aside", ChatRole.User)];

        CompactedConversation.AsRead(side, summary).Select(Shape).ShouldBe(
            [.. CompactedConversation.AsRead([.. _main, .. turn.SoFar().Finished], summary).Select(Shape), "aside"]);
        CompactedConversation.BeforeTurn(side).ShouldNotBeNull().TurnFrom.ShouldBe(side.Count - 1);
    }

    // The reply is read before the line is, so one that ends between the two is in both.
    [Fact]
    public void AReplyThatEndedAsItWasRead_IsReadOnce_AndIsNoLongerBeingWritten()
    {
        var turn = new TurnOnLine(_main, [new ChatMessage(ChatRole.User, "fix them")]);
        Round(turn, 1);
        turn.Stream(Update(ChatRole.Assistant, "m2", new TextContent("Done.")));
        var running = turn.SoFar();
        var kept = turn.End(new TurnEnding.Stopped(), [], [_main[^1]], DateTimeOffset.UnixEpoch).ShouldBeOfType<TurnKept>().Append;

        var since = SideChatLine.CatchUp(SideChatLine.Of(_main), [.. _main, .. kept], running);

        since.Messages.Select(Shape).ShouldBe(["fix them", "s1", "=s1", "Done."]);
        since.Note.ShouldBe(new SideChatNote(ReadsMain: true));
    }

    // A message rerolled is on the main chat's line already while its new answer is written.
    [Fact]
    public void ARerollRunningInTheMainChat_IsReadFromTheMessageItAnswersAgain()
    {
        IReadOnlyList<ChatMessage> main = [Message("u1", ChatRole.User)];
        var turn = new TurnOnLine(main, [Message("u1", ChatRole.User)]);
        Round(turn, 1);

        var since = SideChatLine.CatchUp(
            [.. SideChatLine.Of([.. main, Message("a1", ChatRole.Assistant)]), .. Aside("a")], main, turn.SoFar());

        since.Messages.Select(Shape).ShouldBe(["", "s1", "=s1"]);
        since.Note.ShouldBe(new SideChatNote(ReadsMain: true, Rewritten: true, Replying: true));
    }

    // Taken back since, the main chat is read on from the last message both hold, and the side chat is told.
    [Fact]
    public void AMainChatRewrittenSince_IsReadFromTheLastMessageItStillHolds()
    {
        IReadOnlyList<ChatMessage> side = [.. SideChatLine.Of(_main), .. Aside("a")];

        var since = SideChatLine.CatchUp(side, [.. _main.Take(4), Message("u2b", ChatRole.User)], null);
        since.Messages.Select(m => m.Text).ShouldBe(["", "u2b"]);
        since.Note.Rewritten.ShouldBeTrue();

        SideChatLine.CatchUp(side, [.. _main.Take(4)], null)
            .ShouldSatisfyAllConditions(gone => gone.Messages.ShouldBeEmpty(), gone => gone.Note.Rewritten.ShouldBeTrue());
    }

    // Opened before the main chat had said anything, it begins with nothing.
    [Fact]
    public void OneThatBeganWithNothing_ReadsAllThereIs()
    {
        var since = SideChatLine.CatchUp([], _main, null);

        since.Messages.Count.ShouldBe(_main.Count);
        since.Note.ShouldBe(new SideChatNote(ReadsMain: true));
    }

    // A conversation from before messages were given names.
    [Fact]
    public void MessagesWithNoNames_AreKnownAgainByWhatTheySay()
    {
        IReadOnlyList<ChatMessage> main = [new(ChatRole.User, "hola"), new(ChatRole.Assistant, "buenas")];

        SideChatLine.CatchUp(SideChatLine.Of(main), main, null).ShouldSatisfyAllConditions(
            since => since.Messages.ShouldBeEmpty(), since => since.Note.Rewritten.ShouldBeFalse());
    }

    private static IReadOnlyList<ChatMessage> Aside(string id) =>
        [Message(id, ChatRole.User), Message($"{id}-answer", ChatRole.Assistant)];

    // As the framework streams one: every result of a turn under one id.
    private static void Round(TurnOnLine turn, int number)
    {
        turn.Stream(Update(ChatRole.Assistant, $"m{number}", new FunctionCallContent($"s{number}", "look")));
        turn.Stream(Update(ChatRole.Tool, "results", new FunctionResultContent($"s{number}", "seen")));
    }

    private static AgentResponseUpdate Update(ChatRole role, string id, AIContent content) => new(role, [content]) { MessageId = id };

    private static string Shape(ChatMessage message) => string.Join('+', message.Contents.Select(c => c switch
    {
        FunctionCallContent call => call.CallId,
        FunctionResultContent result => $"={result.CallId}",
        _ => c.ToString()
    }));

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
using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// A turn as a side chat reads it while it runs, and a side chat's own turn, which reads its main chat's news first.
public partial class TurnOnLineTests
{
    private static FunctionCallContent Look(string id) => new(id, "look");

    private static FunctionResultContent Seen(string id, string what = "seen") => new(id, what);

    // Its finished rounds are messages a model can be sent, thoughts and all: every call in them has its result. What
    // came after the last of them is not, however much of it there is.
    [Fact]
    public void ARunningTurn_IsWhatItWasAsked_AndEveryRoundItFinished_ApartFromWhatIsUnderWay()
    {
        var asked = Said("fix them");
        asked.SetModel("the/model");
        var turn = new TurnOnLine([], [asked]);
        turn.Add(SkillLoad());
        foreach (var update in new[]
                 {
                     Streamed("m1", new TextReasoningContent("a thought"), new TextContent("Looking."), Look("c1"), Look("c2")),
                     Streamed("t1", Seen("c1")), Streamed("t1", Seen("c2")),
                     Streamed("m2", new TextContent("One more."), Look("c3"), Look("c4")), Streamed("t2", Seen("c3"))
                 })
        {
            turn.Stream(update);
        }

        var soFar = turn.SoFar();

        soFar.Finished.Select(m => string.Join('+', m.Contents.Select(Shape))).ShouldBe(
            ["fix them", "host-1", "=host-1", "~a thought+Looking.+c1+c2", "=c1+=c2"]);
        soFar.Finished.Where(m => m.MessageId is not null).ShouldAllBe(m => m.GetModel() == "the/model");
        soFar.UnderWay.SelectMany(m => m.Contents.Select(Shape)).ShouldBe(["One more.", "c3", "c4", "=c3"]);
    }

    // A side chat that read it running must know it again in the history.
    [Fact]
    public void ARunningTurnsMessages_HaveTheNamesTheyAreKeptUnder()
    {
        var turn = new TurnOnLine([], [Said("fix them")]);
        turn.Stream(Streamed("m1", Look("c1")));
        turn.Stream(Streamed("t1", Seen("c1")));
        var running = turn.SoFar().Finished;

        var kept = turn.End(new TurnEnding.Stopped(), [], [], _at).ShouldBeOfType<TurnKept>().Append;

        running[0].GetEntryId().ShouldNotBeNull().ShouldBe(kept[0].GetEntryId());
        running.Skip(1).Select(m => m.MessageId).ShouldBe(kept.Skip(1).Select(m => m.MessageId));
    }

    [Fact]
    public void ATurnThatRetriesAFailedOne_IsReadUnderTheFailedMessagesName()
    {
        Take(new TurnEnding.Failed(Refusal), Named(ChatRole.User, "hola", "u1"));
        var turn = new TurnOnLine([.. _line], [Again("hola")]);

        var kept = turn.End(Answered("answer"), [], [_line[^1]], _at).ShouldBeOfType<TurnKept>().Append;

        kept[0].GetEntryId().ShouldBe("u1");
    }

    [Fact]
    public void ReadWhileItIsWritten_ItIsNeverCaughtHalfWay()
    {
        var turn = new TurnOnLine([], [Said("go")]);
        using var writing = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var writer = Task.Run(() =>
        {
            for (var i = 0; !writing.IsCancellationRequested; i++)
            {
                turn.Stream(Streamed($"m{i}", Look($"c{i}")));
                turn.Stream(Streamed($"t{i}", Seen($"c{i}")));
                Thread.Yield();
            }
        });

        while (!writer.IsCompleted)
        {
            turn.SoFar().Finished.Count.ShouldBeGreaterThan(0);
        }

        writer.IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact]
    public void ASideChatsTurn_ReadsAndKeepsTheNewsAheadOfItsMessage()
    {
        _line.AddRange([Named(ChatRole.User, "earlier", "u0"), Named(ChatRole.Assistant, "old", "a0")]);

        TakeWithNews(Answered("ok"), [Said("and now?")], News("it is done")).ShouldBe(["earlier", "old", "it is done", "and now?"]);

        _line.Select(m => m.Text).ShouldBe(["earlier", "old", "it is done", "and now?", "ok"]);
    }

    // The model never reads a failed turn, so the news it was given would be lost with it: the next turn reads it anew.
    [Fact]
    public void NewsReadByATurnThatFailed_IsNotKept_AndItsRetryKeepsItInItsPlace()
    {
        TakeWithNews(new TurnEnding.Failed(Refusal), [Named(ChatRole.User, "and now?", "u1")], News("it is done"));
        _line.Select(m => m.Text).ShouldBe(["and now?", Refusal]);

        TakeWithNews(Answered("ok"), [Again("and now?")], News("it is done"));

        _line.Select(m => m.Text).ShouldBe(["it is done", "and now?", "ok"]);
        _line[1].GetEntryId().ShouldBe("u1");
    }

    // The message is on the line already, and what it is answered with now was read before it.
    [Fact]
    public void ARerollThatReadsNews_MovesItsMessageBehindIt_UnderItsName_WithWhatItIsToldNow()
    {
        EndsOnAMessageToReroll();
        _line[^1].SetTimestamp(_at.AddDays(-1));
        var again = Named(ChatRole.User, "hola", "u1");
        again.SetSideChat(new SideChatNote(ReadsMain: true, Replying: true));

        TakeWithNews(Answered("ok"), [again], News("it is done"));

        _line.Select(m => m.Text).ShouldBe(["earlier", "old", "it is done", "hola", "ok"]);
        (_line[3].GetEntryId(), _line[3].GetTimestamp(), _line[3].GetSideChat())
            .ShouldBe(("u1", _at.AddDays(-1), new SideChatNote(ReadsMain: true, Replying: true)));
    }

    // Behind another writer's words the message cannot move, and kept after it the news would come between the question
    // and its answer.
    [Fact]
    public void ARerollWhoseLineMovedOn_KeepsNoNews()
    {
        EndsOnAMessageToReroll();

        TakeWithNews(Answered("ok"), [Named(ChatRole.User, "hola", "u1")], News("it is done"), AnotherAdds);

        _line.Select(m => m.Text).ShouldBe(["earlier", "old", "hola", "the oven is on", "ok"]);
    }

    private static IReadOnlyList<ChatMessage> News(string text) => [Named(ChatRole.Assistant, text, $"news-{text}")];

    private IReadOnlyList<string> TakeWithNews(
        TurnEnding ending, IReadOnlyList<ChatMessage> asked, IReadOnlyList<ChatMessage> news, Action? meanwhile = null) =>
        [.. Take(ending, asked, added: null, meanwhile, streamed: null, news).Select(m => m.Text)];

    private static string Shape(AIContent content) => content switch
    {
        TextReasoningContent thought => $"~{thought.Text}",
        TextContent text => text.Text,
        FunctionCallContent call => call.CallId,
        FunctionResultContent result => $"={result.CallId}",
        _ => content.GetType().Name
    };
}
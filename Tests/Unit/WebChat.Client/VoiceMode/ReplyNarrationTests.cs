using Shouldly;
using WebChat.Client.State.VoiceMode;

namespace Tests.Unit.WebChat.Client.VoiceMode;

// A reply reaches the page as the whole text so far, again and again. What is said is cut from it
// in sentence runs, each said once, in order, so speech starts while the agent is still writing.
public sealed class ReplyNarrationTests
{
    private readonly ReplyNarration _sut = new(firstMinChars: 20, minChars: 60);

    [Fact]
    public void NothingIsSaid_UntilASentenceLongEnoughHasEnded()
    {
        _sut.Heard("m1", "Hola. ").ShouldBeEmpty();
        _sut.Heard("m1", "Hola. Mañana lloverá por la").ShouldBeEmpty();

        _sut.Heard("m1", "Hola. Mañana lloverá por la tarde. Lleva")
            .ShouldBe(["Hola. Mañana lloverá por la tarde."]);
    }

    // The first run goes at a low bar because somebody is waiting; the ones after it are covered
    // by audio already playing, and fewer, longer requests leave fewer seams.
    [Fact]
    public void LaterRuns_WaitForMoreText_AndAreNeverSaidTwice()
    {
        _sut.Heard("m1", "Mañana lloverá por la tarde. ");
        const string more = "Mañana lloverá por la tarde. Lleva paraguas. ";

        _sut.Heard("m1", more).ShouldBeEmpty();
        _sut.Heard("m1", more + "El jueves saldrá el sol y subirá la temperatura bastante. Y")
            .ShouldBe(["Lleva paraguas. El jueves saldrá el sol y subirá la temperatura bastante."]);
    }

    [Fact]
    public void TheEnd_SaysWhateverIsLeft()
    {
        _sut.Heard("m1", "Mañana lloverá por la tarde. Lleva paraguas");

        _sut.Ended().ShouldBe(["Lleva paraguas"]);
        _sut.Ended().ShouldBeEmpty();
        _sut.SpokeAny.ShouldBeTrue();
    }

    // The one word before slow work ("Buscando.") is never long enough to be a run of its own; the
    // tool call it precedes is what says it is whole.
    [Fact]
    public void AToolCall_SaysWhatWasWrittenBeforeIt()
    {
        _sut.Heard("m1", "Buscando.").ShouldBeEmpty();

        _sut.Heard("m1", "Buscando.", toolsBegan: true).ShouldBe(["Buscando."]);
        _sut.Heard("m1", "Buscando.", toolsBegan: true).ShouldBeEmpty();
    }

    // After its tools the reply carries on as another message, whose text starts over.
    [Fact]
    public void ANewMessage_SaysTheOldOnesRest_AndStartsOver()
    {
        _sut.Heard("m1", "Un momento");

        _sut.Heard("m2", "Veintiún").ShouldBe(["Un momento"]);
        _sut.Ended().ShouldBe(["Veintiún"]);
    }

    // The page closes off a bubble mid-reply and the same message's text starts again from empty.
    [Fact]
    public void TextThatStartsOverUnderTheSameMessage_IsNotMistakenForWhatWasSaid()
    {
        _sut.Heard("m1", "Mañana lloverá por la tarde. Lleva");

        _sut.Heard("m1", "paraguas").ShouldBe(["Lleva"]);
        _sut.Ended().ShouldBe(["paraguas"]);
    }

    [Fact]
    public void AReplyWithNoWords_SaysNothing()
    {
        _sut.Heard("m1", "");

        _sut.Ended().ShouldBeEmpty();
        _sut.SpokeAny.ShouldBeFalse();
    }

    // One request to speak has a cap; a wall of text with no sentence end is cut at a space.
    [Fact]
    public void ARunPastTheCap_IsCutAtASpace()
    {
        var sut = new ReplyNarration(firstMinChars: 20, minChars: 60, maxChars: 30);
        sut.Heard("m1", "uno dos tres cuatro cinco seis siete ocho nueve diez");

        var runs = sut.Ended();

        runs.ShouldAllBe(run => run.Length <= 30);
        string.Join(" ", runs).ShouldBe("uno dos tres cuatro cinco seis siete ocho nueve diez");
    }
}
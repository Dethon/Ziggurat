using Domain.Monitor;
using Shouldly;
using WebChat.Client.State.Composer;

namespace Tests.Unit.WebChat.Client.State;

public class ComposerCommandsTests
{
    // Stop and a conversation's delete are this page's /cancel and /clear: offered as words too, each
    // would be a second way to do what a control already does.
    [Fact]
    public void Offered_IsCompactAlone_WhereNothingWasCutOff()
    {
        ComposerCommands.Offered().Select(c => c.Word).ShouldBe([ChatCommandWords.Compact]);
    }

    // Only beside a conversation: one not started yet has nothing to be beside, and a side chat opens no other.
    [Fact]
    public void Offered_WhereASideChatMayOpen_IsBtwToo()
    {
        ComposerCommands.Offered(canAskAside: true).Select(c => c.Word).ShouldBe([ChatCommandWords.Compact, "/btw"]);
        ComposerCommands.Matching("/b", canAskAside: true).Select(c => c.Word).ShouldBe(["/btw"]);
        ComposerCommands.Matching("/si", canAskAside: true).Select(c => c.Word).ShouldBe(["/btw"]);
        ComposerCommands.Matching("/b").ShouldBeEmpty();
    }

    // Continue by name, only while there is a cut-off turn for it to carry on.
    [Fact]
    public void Offered_WhereTheLastTurnWasCutOff_IsContinueToo()
    {
        ComposerCommands.Offered(canContinue: true).Select(c => c.Word).ShouldBe([ChatCommandWords.Compact, "/continue"]);
        ComposerCommands.Matching("/con", canContinue: true).Select(c => c.Word).ShouldBe(["/continue"]);
        ComposerCommands.Matching("/con", canContinue: false).ShouldBeEmpty();
    }

    // A word offered here is the agent's command or the page's own act: anything else would be sent
    // to the model as a message.
    [Fact]
    public void Offered_EveryWordIsACommandTheAgentTakes_OrThePagesOwn()
    {
        ComposerCommands.Offered(canContinue: true, canAskAside: true)
            .ShouldAllBe(c => ChatCommandParser.Parse(c.Word) != null
                              || ComposerCommands.CarriesOn(c.Word, canContinue: true)
                              || ComposerCommands.AsksAside(c.Word) != null);
    }

    // Continue's word is the page's to act on, never a message — while it is offered. With nothing
    // to carry on it is words like any other.
    [Theory]
    [InlineData("/continue", true, true)]
    [InlineData(" /Continue\n", true, true)]
    [InlineData("/continue", false, false)]
    [InlineData("/continue now", true, false)]
    [InlineData("/compact", true, false)]
    [InlineData(null, true, false)]
    public void CarriesOn_IsContinuesWordWhileItIsOffered(string? text, bool canContinue, bool carriesOn)
    {
        ComposerCommands.CarriesOn(text, canContinue).ShouldBe(carriesOn);
    }

    [Theory]
    [InlineData("/btw why is it red?", "why is it red?")]
    [InlineData("  /BTW\twhy?\nand how? ", "why?\nand how?")]
    [InlineData("/side why?", "why?")]
    [InlineData("/btw /btw why?", "why?")]
    [InlineData("/btw", null)]
    [InlineData("/btw  ", null)]
    [InlineData("/btw/ why?", null, false)]
    [InlineData("/btween us", null, false)]
    [InlineData("by the way /btw", null, false)]
    [InlineData("why?", null, false)]
    [InlineData(null, null, false)]
    public void AsksAside_IsBtwAndWhatFollowsIt(string? text, string? words, bool asks = true)
    {
        ComposerCommands.AsksAside(text).ShouldBe(asks ? new AsideAsk(words) : null);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/c")]
    [InlineData("/comp")]
    [InlineData("/COMP")]
    [InlineData("/compact")]
    public void Matching_TheStartOfACommand_OffersIt(string text)
    {
        ComposerCommands.Matching(text).Select(c => c.Word).ShouldBe([ChatCommandWords.Compact]);
    }

    // Only the whole text being the start of a word is someone writing a command: a slash further in,
    // or anything after the word, is a message.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("/x")]
    [InlineData("/compacted")]
    [InlineData("/compact ")]
    [InlineData("/comp act")]
    [InlineData(" /comp")]
    [InlineData("see /comp")]
    [InlineData("/comp\n")]
    public void Matching_AnythingElse_OffersNothing(string? text)
    {
        ComposerCommands.Matching(text).ShouldBeEmpty();
    }

    [Fact]
    public void Menu_ForTheStartOfACommand_IsOpenAndCompletesIt()
    {
        var menu = CommandMenu.For("/co");

        menu.IsOpen.ShouldBeTrue();
        menu.Completion("/co").ShouldBe(ChatCommandWords.Compact);
    }

    // Enter writes the word out once; on the word written out it sends, or it would complete for ever.
    [Theory]
    [InlineData("/compact")]
    [InlineData("/Compact")]
    public void Menu_ForTheWholeWord_StaysOpenAndCompletesNothing(string text)
    {
        var menu = CommandMenu.For(text);

        menu.IsOpen.ShouldBeTrue();
        menu.Completion(text).ShouldBeNull();
    }

    // Its words follow on the same line, so it is written out ready for them; alone it opens an empty one.
    [Theory]
    [InlineData("/b", "/btw ")]
    [InlineData("/sid", "/btw ")]
    [InlineData("/btw", null)]
    [InlineData("/side", null)]
    public void Menu_ForACommandWithWords_WritesItOutReadyForThem(string text, string? written)
    {
        CommandMenu.For(text, canAskAside: true).Completion(text).ShouldBe(written);
    }

    [Fact]
    public void Menu_ForAMessage_IsClosed()
    {
        var menu = CommandMenu.For("hello");

        menu.IsOpen.ShouldBeFalse();
        menu.Completion("hello").ShouldBeNull();
    }

    [Fact]
    public void Menu_TheHighlightGoesRoundItsCommands()
    {
        ComposerCommand[] commands = [new("/one", ""), new("/two", ""), new("/three", "")];

        new CommandMenu(commands, 0).Moved(1).ShouldBe(1);
        new CommandMenu(commands, 2).Moved(1).ShouldBe(0);
        new CommandMenu(commands, 0).Moved(-1).ShouldBe(2);
        new CommandMenu(commands, 1).Completion("/t").ShouldBe("/two");
    }

    // The highlight is kept by the composer across keystrokes, and the list under it shortens.
    [Fact]
    public void Menu_AHighlightPastItsCommands_IsTheLast()
    {
        CommandMenu.For("/co", highlighted: 5).Highlighted.ShouldBe(0);
    }
}
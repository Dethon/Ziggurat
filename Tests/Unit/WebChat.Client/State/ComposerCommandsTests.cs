using Domain.Monitor;
using Shouldly;
using WebChat.Client.State.Composer;

namespace Tests.Unit.WebChat.Client.State;

public class ComposerCommandsTests
{
    // Stop and a conversation's delete are this page's /cancel and /clear: offered as words too, each
    // would be a second way to do what a control already does.
    [Fact]
    public void Offered_IsCompactAlone()
    {
        ComposerCommands.Offered.Select(c => c.Word).ShouldBe([ChatCommandWords.Compact]);
    }

    // A word offered here and not taken there would be sent to the model as a message.
    [Fact]
    public void Offered_EveryWordIsACommandTheAgentTakes()
    {
        ComposerCommands.Offered.ShouldAllBe(c => ChatCommandParser.Parse(c.Word) != null);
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
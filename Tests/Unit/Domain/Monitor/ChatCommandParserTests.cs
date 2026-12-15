using Domain.Monitor;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

public class ChatCommandParserTests
{
    [Theory]
    [InlineData(ChatCommandWords.Cancel, ChatCommand.Cancel)]
    [InlineData(ChatCommandWords.Clear, ChatCommand.Clear)]
    [InlineData(ChatCommandWords.Compact, ChatCommand.Compact)]
    [InlineData("/COMPACT", ChatCommand.Compact)]
    public void Parse_ACommandsWord_IsThatCommand(string prompt, ChatCommand expected)
    {
        ChatCommandParser.Parse(prompt).ShouldBe(expected);
    }

    // A phone's keyboard leaves a space after a word it completed, and its Enter is a new line: sent
    // as words, the command was a message for the model to answer.
    [Theory]
    [InlineData("/compact ")]
    [InlineData("/compact\n")]
    [InlineData("  /compact")]
    public void Parse_ACommandWithSpaceAroundIt_IsStillTheCommand(string prompt)
    {
        ChatCommandParser.Parse(prompt).ShouldBe(ChatCommand.Compact);
    }

    [Theory]
    [InlineData("/compact this please")]
    [InlineData("please /compact")]
    [InlineData("/")]
    [InlineData("")]
    public void Parse_AnythingElse_IsAMessage(string prompt)
    {
        ChatCommandParser.Parse(prompt).ShouldBeNull();
    }
}
using Shouldly;
using WebChat.Client.Helpers;
using WebChat.Client.Models;

namespace Tests.Unit.WebChat.Client.Helpers;

public sealed class SideChatWordsTests
{
    [Fact]
    public void Quoted_MarksEveryLineAndLeavesRoomBelowForWhatIsAskedOfIt()
    {
        SideChatWords.Quoted("  First line\r\n\nSecond line \n").ShouldBe("> First line\n>\n> Second line\n\n");
    }

    [Fact]
    public void ForMainChat_SaysWhereTheWordsCameFrom()
    {
        SideChatWords.ForMainChat("Port 6379.").ShouldBe("From a side chat:\n\n> Port 6379.\n\n");
    }

    [Fact]
    public void LastAnswer_PassesOverWhatIsNoAnswer()
    {
        IReadOnlyList<ChatMessageModel> rows =
        [
            new() { Role = "assistant", Content = "First" },
            new() { Role = "assistant", Content = "Second" },
            new() { Role = "assistant", Content = "", NoReply = true },
            new() { Role = "assistant", Content = "Out of credit", IsError = true },
            new() { Role = "user", Content = "And now?" }
        ];

        SideChatWords.LastAnswer(rows).ShouldBe("Second");
        SideChatWords.LastAnswer([rows[4]]).ShouldBeNull();
    }
}
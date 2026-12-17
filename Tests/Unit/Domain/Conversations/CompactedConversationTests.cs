using Domain.Conversations;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

public class CompactedConversationTests
{
    private static ChatMessage Calls(params string[] ids) =>
        new(ChatRole.Assistant, [.. ids.Select(id => (AIContent)new FunctionCallContent(id, "look"))]);

    private static ChatMessage Results(params string[] ids) =>
        new(ChatRole.Tool, [.. ids.Select(id => (AIContent)new FunctionResultContent(id, "seen"))]);

    // A reader is shown a round's calls in the order the model made them, and the round is over after
    // the last of those, whichever of them answered last.
    [Fact]
    public void TheCallARoundIsShownToEndOn_IsTheLastTheModelMadeInIt()
    {
        List<ChatMessage> line =
        [
            new(ChatRole.User, "go"), Calls("c1"), Results("c1"), Calls("c2", "c3", "c4"), Results("c4", "c2", "c3")
        ];

        CompactedConversation.EndOf(line).ShouldBe("c3");
        CompactedConversation.LastCallOfRound(line, "c3").ShouldBe("c4");
        CompactedConversation.LastCallOfRound(line, "c1").ShouldBe("c1");
    }

    [Fact]
    public void ACallTheLineDoesNotHold_IsItsOwnRoundsEnd()
    {
        CompactedConversation.LastCallOfRound([new(ChatRole.User, "go"), Results("c9")], "c9").ShouldBe("c9");
    }
}
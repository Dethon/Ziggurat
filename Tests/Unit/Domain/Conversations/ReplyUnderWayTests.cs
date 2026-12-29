using Domain.Conversations;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// What a side chat is told of a reply past its last finished step, none of which is a message yet.
public class ReplyUnderWayTests
{
    [Fact]
    public void NothingUnderWay_IsNothingToTell() => ReplyUnderWay.Told([]).ShouldBeNull();

    // Calls written together may end apart: one has its result while another runs.
    [Fact]
    public void WordsAndCalls_AreToldInOrder_ACallWithItsResultOnceItHasOne()
    {
        var told = ReplyUnderWay.Told(
        [
            new ChatMessage(ChatRole.Assistant,
            [
                new TextReasoningContent("hmm"), new TextContent("Running both."), Call("c1", "dotnet test"), Call("c2", "cargo test")
            ]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "3 failed")])
        ]);

        told.ShouldBe(
            """
            assistant: Running both.
            assistant called bash {"command":"dotnet test"} -> 3 failed
            assistant called bash {"command":"cargo test"} (still running)
            """);
    }

    [Fact]
    public void ALongReply_KeepsItsNewestWords()
    {
        var told = ReplyUnderWay.Told(
        [
            new ChatMessage(ChatRole.Assistant, "the start"),
            new ChatMessage(ChatRole.Assistant, $"{new string('x', ReplyUnderWay.MaxLength)} the end")
        ]).ShouldNotBeNull();

        told.ShouldStartWith(ReplyUnderWay.EarlierLeftOut);
        told.ShouldEndWith(" the end");
        told.ShouldNotContain("the start");
        told.Length.ShouldBeLessThanOrEqualTo(ReplyUnderWay.MaxLength + ReplyUnderWay.EarlierLeftOut.Length + 1);
    }

    private static FunctionCallContent Call(string id, string command) =>
        new(id, "mcp__sandbox__bash", new Dictionary<string, object?> { ["command"] = command });
}
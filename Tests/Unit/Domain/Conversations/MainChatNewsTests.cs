using Domain.Conversations;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Domain.Extensions;
using Microsoft.Extensions.AI;
using Shouldly;

namespace Tests.Unit.Domain.Conversations;

// What a side chat's turn is told of the main chat: what went on there since the side chat last read it, the reply
// still being written included.
public class MainChatNewsTests
{
    private static readonly IReadOnlyList<ChatMessage> _line =
    [
        Said("u1", ChatRole.User, "hola", "Fran"), Said("a1", ChatRole.Assistant, "buenas"),
        Said("u2", ChatRole.User, "run the tests", "Fran"),
        Named("c", new ChatMessage(ChatRole.Assistant, [new TextContent("On it."), Call("c1", "mcp__sandbox__bash", "command", "dotnet test")])),
        Named("r", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "3 failed")])),
        Said("a2", ChatRole.Assistant, "Three failed.")
    ];

    [Fact]
    public void NothingSaidSince_IsNoNews()
    {
        var note = MainChatNews.Since(_line, "a2", null);

        (note.Through, note.News, note.Replying).ShouldBe(("a2", null, false));
    }

    [Fact]
    public void WhatWasSaidAndDoneSince_IsToldInOrder_ACallWithItsAnswer()
    {
        var note = MainChatNews.Since(_line, "a1", null);

        note.Through.ShouldBe("a2");
        note.News.ShouldBe(
            """
            Fran: run the tests
            assistant: On it.
            assistant called bash {"command":"dotnet test"} -> 3 failed
            assistant: Three failed.
            """);
    }

    [Fact]
    public void AChatOpenedBeforeAnythingWasSaid_IsToldAllOfIt() =>
        MainChatNews.Since(_line, null, null).News.ShouldNotBeNull().ShouldStartWith("Fran: hola\nassistant: buenas");

    // Rewritten since, the main chat no longer holds the message the side chat read up to.
    [Fact]
    public void AMessageTheMainChatNoLongerHolds_IsToldAllOfIt() =>
        MainChatNews.Since(_line, "gone", null).News.ShouldNotBeNull().ShouldStartWith("Fran: hola");

    // The stream keeps a turn a while after the history holds it, and none of that is told twice.
    [Fact]
    public void TheReplyBeingWritten_IsToldAsFarAsItGot_AndWhatTheHistoryHoldsOnce()
    {
        var kept = _line.ToList();
        kept[2].SetSentAs("send-2");
        kept[5].MessageId = "m2";
        IReadOnlyList<ChatStreamMessage> running =
        [
            new() { Content = "run the tests", UserMessage = new UserMessageInfo("fran", null, "Fran", "send-2") },
            new() { MessageId = "m2", Content = "Three failed." },
            new() { IsComplete = true },
            new() { Content = "fix them", UserMessage = new UserMessageInfo("fran", null, "Fran", "send-3") },
            new()
            {
                MessageId = "m3", Content = "Reading the first", Reasoning = "hmm",
                Tools = [new ToolCallStep { CallId = "c9", Name = "mcp__sandbox__fs_read", Arguments = """{"path":"a.cs"}""" }]
            }
        ];

        var note = MainChatNews.Since(kept, "a2", running);

        (note.Through, note.Replying).ShouldBe(("a2", true));
        note.News.ShouldBe(
            """
            Fran: fix them
            assistant: Reading the first
            assistant called fs_read {"path":"a.cs"} (still running)
            """);
    }

    [Fact]
    public void AFailedTurn_IsNoNews() =>
        MainChatNews.Since([.. _line, FailedTurns.Failed(Said("u3", ChatRole.User, "again")), FailedTurns.Failed(Said("e3", ChatRole.Assistant, "out of credit"))], "a2", null)
            .News.ShouldBeNull();

    // A long call's arguments and answer are cut, and of a long stretch the newest is kept.
    [Fact]
    public void MoreThanFits_KeepsTheNewest_AndSaysSo()
    {
        var long_ = new string('x', 3_000);
        IReadOnlyList<ChatMessage> line =
        [
            .. Enumerable.Range(0, 10).Select(i => Said($"m{i}", ChatRole.Assistant, $"{i} {long_}")),
            Named("c", new ChatMessage(ChatRole.Assistant, [Call("c1", "bash", "command", long_)])),
            Named("r", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", long_)])),
            Said("end", ChatRole.Assistant, "done")
        ];

        var news = MainChatNews.Since(line, null, null).News.ShouldNotBeNull();

        news.Length.ShouldBeLessThanOrEqualTo(MainChatNews.MaxLength + MainChatNews.EarlierLeftOut.Length + 1);
        news.ShouldStartWith(MainChatNews.EarlierLeftOut);
        news.ShouldEndWith("assistant: done");
        news.ShouldContain("assistant: 9 x");
        news.ShouldNotContain("assistant: 0 x");
    }

    // One message past the whole room is still told, by its end: what it says last is where the main chat is now.
    [Fact]
    public void AMessageLongerThanTheRoom_IsToldByItsEnd() =>
        MainChatNews.Since([Said("a", ChatRole.Assistant, new string('x', 20_000) + " the end")], null, null)
            .News.ShouldNotBeNull().ShouldEndWith("x the end");

    private static FunctionCallContent Call(string id, string name, string argument, string value) =>
        new(id, name, new Dictionary<string, object?> { [argument] = value });

    private static ChatMessage Said(string id, ChatRole role, string text, string? sender = null)
    {
        var message = Named(id, new ChatMessage(role, text));
        message.SetSenderId(sender);
        return message;
    }

    private static ChatMessage Named(string id, ChatMessage message)
    {
        message.SetEntryId(id);
        return message;
    }
}
using Domain.DTOs.WebChat;
using McpChannelSignalR.Internal;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

public class StreamBufferTests
{
    [Fact]
    public void Add_TextChunks_AggregatesBySameMessageId()
    {
        var sut = new StreamBuffer();
        sut.Add(new ChatStreamMessage { Content = "Hello ", MessageId = "m1" });
        sut.Add(new ChatStreamMessage { Content = "World", MessageId = "m1" });

        var messages = sut.GetAll();
        messages.Count.ShouldBe(1);
        messages[0].Content.ShouldBe("Hello World");
    }

    [Fact]
    public void Add_UserMessage_AlwaysNewEntry()
    {
        var sut = new StreamBuffer();
        sut.Add(new ChatStreamMessage { UserMessage = new UserMessageInfo("u1", DateTimeOffset.UtcNow) });
        sut.Add(new ChatStreamMessage { UserMessage = new UserMessageInfo("u1", DateTimeOffset.UtcNow) });

        sut.GetAll().Count.ShouldBe(2);
    }

    // A reply that works for half an hour writes hundreds of messages, its calls' answers all under one id
    // written first of them. Kept to its last hundred, a page coming back to it drew the reply without its
    // start and every earlier call as still running, the answers message long dropped.
    [Fact]
    public void Add_AReplyOfHundredsOfMessages_IsKeptWhole_EveryCallAnswered()
    {
        var sut = new StreamBuffer();
        sut.Add(new ChatStreamMessage { Content = "go", UserMessage = new UserMessageInfo("u1", DateTimeOffset.UtcNow) });
        for (var i = 0; i < 300; i++)
        {
            sut.Add(new ChatStreamMessage { Tools = [new ToolCallStep { CallId = $"c{i}", Name = "search" }], MessageId = $"gen-{i}" });
            sut.Add(new ChatStreamMessage { Tools = [new ToolCallStep { CallId = $"c{i}", Result = "found" }], MessageId = "answers" });
        }

        var messages = sut.GetAll();
        messages[0].Content.ShouldBe("go");
        messages[1].MessageId.ShouldBe("gen-0");
        messages.Single(m => m.MessageId == "answers").Tools!.Count.ShouldBe(300);
    }

    // What is let go is whole turns: the history holds a turn once it ended, and the two before the running
    // turn stay, since a steer is written the moment the reply it cut ends, before that reply is kept, and a
    // fire's turn may have started inside it.
    [Fact]
    public void Add_APersonsMessageStartingATurn_LetsGoOfEverythingBeforeTheTwoTurnsBeforeIt()
    {
        var sut = new StreamBuffer();
        sut.Add(new ChatStreamMessage { Content = "zeroth", UserMessage = new UserMessageInfo("u1", DateTimeOffset.UtcNow) });
        sut.Add(new ChatStreamMessage { Content = "zero", MessageId = "m0" });
        sut.Add(new ChatStreamMessage { Content = "first", UserMessage = new UserMessageInfo("u1", DateTimeOffset.UtcNow) });
        sut.Add(new ChatStreamMessage { Content = "one", MessageId = "m1" });
        sut.Add(new ChatStreamMessage { Content = "second", UserMessage = new UserMessageInfo("u1", DateTimeOffset.UtcNow) });
        sut.Add(new ChatStreamMessage { Content = "and with it", UserMessage = new UserMessageInfo("u2", DateTimeOffset.UtcNow) });
        sut.Add(new ChatStreamMessage { Content = "two", MessageId = "m2" });
        sut.GetAll().Select(m => m.Content).ShouldBe(["zeroth", "zero", "first", "one", "second", "and with it", "two"]);

        sut.Add(new ChatStreamMessage { Content = "third", UserMessage = new UserMessageInfo("u1", DateTimeOffset.UtcNow) });
        sut.Add(new ChatStreamMessage { Content = " more", MessageId = "m2" });
        sut.Add(new ChatStreamMessage { Content = "three", MessageId = "m3" });

        sut.GetAll().Select(m => m.Content).ShouldBe(["first", "one", "second", "and with it", "two more", "third", "three"]);
    }

    // A page coming back names every message of the buffer it was handed as it opens its wire. Past what
    // the hub takes in one message the connection is closed instead, and the page never rejoins the reply.
    [Fact]
    public void AFullBuffersSeen_FitsInOneMessageToTheHub()
    {
        var full = Enumerable.Range(0, StreamBuffer.Ceiling)
            .Select(i => new ChatStreamMessage { Content = "words", Reasoning = "thought", MessageId = $"gen-1796493789-{i:D8}XpjbdlSfALvME4hzKtxDXpjbdlSfALvME4hz" })
            .ToList();

        var seen = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            StreamSeen.Of(full) with
            {
                Messages = [.. StreamSeen.Of(full).Messages.Select(m => m with { Content = int.MaxValue, Reasoning = int.MaxValue, Tools = int.MaxValue })]
            });

        ((long)seen.Length).ShouldBeLessThan(global::McpChannelSignalR.Modules.ConfigModule.MaxReceiveBytes / 2);
    }

    // The last resort for a turn that never ends, far past any reply a person waits for.
    [Fact]
    public void Add_PastItsCeiling_LetsGoOfTheOldest()
    {
        var sut = new StreamBuffer();
        for (var i = 0; i <= StreamBuffer.Ceiling; i++)
        {
            sut.Add(new ChatStreamMessage { Content = $"msg-{i}", MessageId = $"id-{i}" });
        }

        var messages = sut.GetAll();
        messages.Count.ShouldBe(StreamBuffer.Ceiling);
        messages[0].Content.ShouldBe("msg-1");
    }

    [Fact]
    public void Add_ReasoningChunks_AggregatesByMessageId()
    {
        var sut = new StreamBuffer();
        sut.Add(new ChatStreamMessage { Reasoning = "Think ", MessageId = "m1" });
        sut.Add(new ChatStreamMessage { Reasoning = "more", MessageId = "m1" });

        var messages = sut.GetAll();
        messages.Count.ShouldBe(1);
        messages[0].Reasoning.ShouldBe("Think more");
    }

    // A call's answer comes under the call's own message id and folds into the call, so a page joining
    // later is handed each call once, answered.
    [Fact]
    public void Add_ToolSteps_FoldEachAnswerIntoItsCall()
    {
        var sut = new StreamBuffer();
        sut.Add(new ChatStreamMessage { Tools = [new ToolCallStep { CallId = "c1", Name = "glob" }], MessageId = "m1" });
        sut.Add(new ChatStreamMessage { Tools = [new ToolCallStep { CallId = "c2", Name = "read" }], MessageId = "m1" });
        sut.Add(new ChatStreamMessage
        {
            Tools = [new ToolCallStep { CallId = "c1", Result = "a.txt", Outcome = ToolCallOutcome.Done }], MessageId = "m1"
        });

        var tools = sut.GetAll().ShouldHaveSingleItem().Tools!;
        tools.Select(t => (t.CallId, t.Name, t.Result)).ShouldBe([("c1", "glob", "a.txt"), ("c2", "read", null)]);
    }
}
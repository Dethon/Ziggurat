using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public sealed class SideChatEffectTests
{
    private static readonly AttachmentReference _photo = File("10-20/photo");

    [Fact]
    public async Task AConversationOpened_AsksForItsSideChats_AndFollowsTheOneReplying()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetSideChats", new TopicPage(
            [TestChat.SideChat("side-1", "main-1"), TestChat.SideChat("side-2", "main-1", 31, 41)], null, ["side-2"]));

        Open(client, "main-1");

        await TestChat.Eventually(() => client.Topics.State.SideChatsOf("main-1").Count == 2);
        transport.Calls.Single(c => c.MethodName == "GetSideChats").Arguments.ShouldBe(["agent-1", "main-1", 10L]);
        await TestChat.Eventually(() => AskedAfter(transport).Contains("side-2"));
        AskedAfter(transport).ShouldNotContain("side-1");
        client.Topics.State.OpenSideChat.ShouldBeNull();
    }

    [Fact]
    public async Task AskedOnTheSide_OneIsOpenedBesideTheConversation_AndAskedThere()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Open(client, "main-1");
        client.Dispatcher.Dispatch(new ReturnToComposer("main-1", [new ReturnedMessage("q", "", [_photo], null)]));
        var copy = File("30-40/photo");
        AnswerTheStart(transport, [copy]);

        client.Dispatcher.Dispatch(new StartSideChat("main-1", "why is it red?", Typed: "/btw why is it red?"));

        await TestChat.Eventually(() => transport.Calls.Any(c => c.MethodName == "SendTurn"));
        var start = transport.Calls.Single(c => c.MethodName == "StartSideChat").Arguments;
        var side = client.Topics.State.OpenSideChat.ShouldNotBeNull();
        start[..5].ShouldBe(["agent-1", "main-1", 10L, side.TopicId, "why is it red?"]);
        start[5].ShouldBeAssignableTo<IReadOnlyList<AttachmentReference>>().ShouldBe([_photo]);
        client.Topics.State.SelectedTopicId.ShouldBe("main-1");
        client.Topics.State.Topics.ShouldHaveSingleItem().TopicId.ShouldBe("main-1");
        client.Composer.State.For("main-1").ShouldBeEmpty();

        var sent = transport.Calls.Single(c => c.MethodName == "SendTurn").Arguments[0].ShouldBeOfType<TurnRequest>();
        (sent.TopicId, sent.Message).ShouldBe((side.TopicId, "why is it red?"));
        sent.Attachments.ShouldBe([copy]);
        client.Messages.State.MessagesByTopic[side.TopicId].ShouldHaveSingleItem().Content.ShouldBe("why is it red?");
    }

    // The main chat's files are for whatever is written there next.
    [Fact]
    public async Task OpenedWithAQuote_ItWaitsUnsentInItsComposer_UnderANameItsFirstWordsReplace()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Open(client, "main-1");
        client.Dispatcher.Dispatch(new ReturnToComposer("main-1", [new ReturnedMessage("q", "", [_photo], null)]));
        AnswerTheStart(transport);

        client.Dispatcher.Dispatch(new StartSideChat("main-1", Quote: "> it is red"));

        await TestChat.Eventually(() => client.Topics.State.OpenSideChat is not null);
        var side = client.Topics.State.OpenSideChat!;
        var handed = client.Composer.State.Handed.ShouldNotBeNull();
        (handed.TopicId, handed.Text).ShouldBe((side.TopicId, "> it is red"));
        side.NameIsAStandIn.ShouldBeTrue();
        client.Composer.State.For("main-1").ShouldHaveSingleItem();
        transport.Calls.ShouldNotContain(c => c.MethodName == "SendTurn");

        client.Dispatcher.Dispatch(new SendMessage(side.TopicId, "why?"));
        await TestChat.Eventually(() => transport.Calls.Any(c => c.MethodName == "SaveTopic"));
        transport.Calls.Single(c => c.MethodName == "SaveTopic").Arguments[0]
            .ShouldBeOfType<TopicMetadata>().Name.ShouldBe("why?");
    }

    // Under the id it was first asked for under, so an answer lost on its way leaves one side chat and not two.
    [Fact]
    public async Task TheAnswerLost_TheSameOneIsAskedForAgain()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Open(client, "main-1");
        transport.Answer("StartSideChat", _ =>
        {
            client.GoNotLive();
            throw new IOException("the connection was renewed");
        });
        var ordinary = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var back = ordinary();
            AnswerTheStart(back);
            return back;
        };

        client.Dispatcher.Dispatch(new StartSideChat("main-1"));

        await TestChat.Eventually(() => client.Topics.State.OpenSideChat is not null);
        client.Factory.Created.SelectMany(c => c.Calls).Where(c => c.MethodName == "StartSideChat").Select(c => c.Arguments[3])
            .ShouldBe(Enumerable.Repeat<object?>(client.Topics.State.OpenSideChat!.TopicId, 2));
    }

    [Fact]
    public async Task Refused_WhatWasTypedIsBackInTheMainChatsComposer_WithItsFiles()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Open(client, "main-1");
        client.Dispatcher.Dispatch(new ReturnToComposer("main-1", [new ReturnedMessage("q", "", [_photo], null)]));
        transport.Answer("StartSideChat", _ => throw new HubException("No."));

        client.Dispatcher.Dispatch(new StartSideChat("main-1", "why?", Typed: "/btw why?"));

        await TestChat.Eventually(() => client.Composer.State.Handed is not null);
        (client.Composer.State.Handed!.TopicId, client.Composer.State.Handed.Text).ShouldBe(("main-1", "/btw why?"));
        client.Composer.State.For("main-1").ShouldHaveSingleItem().Reference.ShouldBe(_photo);
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe("No.");
        client.Topics.State.OpenSideChat.ShouldBeNull();
    }

    [Fact]
    public async Task PressedTwice_OneIsOpened()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Open(client, "main-1");
        var answer = new TaskCompletionSource<StartedSideChat?>();
        object?[] asked = [];
        transport.Answer("StartSideChat", arguments =>
        {
            asked = arguments;
            return answer.Task;
        });

        client.Dispatcher.Dispatch(new StartSideChat("main-1"));
        client.Dispatcher.Dispatch(new StartSideChat("main-1"));
        answer.SetResult(Started(asked, []));

        await TestChat.Eventually(() => client.Topics.State.OpenSideChat is not null);
        transport.Calls.Count(c => c.MethodName == "StartSideChat").ShouldBe(1);
    }

    // As a conversation opened from the list is.
    [Fact]
    public async Task Opened_ItIsReadFromTheHub_AndMarkedRead()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Open(client, "main-1");
        client.Dispatcher.Dispatch(new AddTopic(Side("side-1", held: 2)));
        transport.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)[TestChat.HistoryMessage("m1", "It is.")]);

        client.Dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));

        await TestChat.Eventually(() => client.Messages.State.For("side-1").Messages.Count == 1);
        await TestChat.Eventually(() => transport.Calls.Any(c =>
            c.MethodName == "MarkTopicRead" && c.Arguments.Contains("side-1")));
        client.Topics.State.Find("side-1")!.UnreadCount.ShouldBe(0);
        transport.Calls.ShouldContain(c => c.MethodName == "GetQueue" && c.Arguments.Contains("side-1"));
        transport.Calls.ShouldNotContain(c => c.MethodName == "GetConversationUsage" && c.Arguments.Contains(30L));
    }

    [Fact]
    public async Task ItsMainChatOpenedAgain_TheSideChatBesideIt_IsCaughtUpToo()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        client.Dispatcher.Dispatch(new TopicsLoaded([MainChat("main-1"), MainChat("main-2")]));
        client.Dispatcher.Dispatch(new SelectTopic("main-1"));
        client.Dispatcher.Dispatch(new AddTopic(Side("side-1")));
        client.Dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));
        client.Dispatcher.Dispatch(new SelectTopic("main-2"));
        await TestChat.Eventually(() => queuesAsked(transport) == 1);

        client.Dispatcher.Dispatch(new SelectTopic("main-1"));

        await TestChat.Eventually(() => queuesAsked(transport) == 2);

        static int queuesAsked(FakeHubConnection transport) =>
            transport.Calls.Count(c => c.MethodName == "GetQueue" && c.Arguments.Contains("side-1"));
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(2, false, false)]
    [InlineData(0, true, false)]
    public async Task Closed_ItIsDeletedWhereNothingWasEverSaidInIt(int held, bool drawn, bool deleted)
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Open(client, "main-1");
        client.Dispatcher.Dispatch(new AddTopic(Side("side-1", held)));
        client.Dispatcher.Dispatch(new MessagesLoaded(
            "side-1", drawn ? [new ChatMessageModel { Role = "user", Content = "why?" }] : []));
        client.Dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));

        client.Dispatcher.Dispatch(new CloseSideChat("main-1"));
        await Eventually.Settle();

        transport.Calls.Where(c => c.MethodName == "DeleteTopic").Select(c => c.Arguments[1])
            .ShouldBe(deleted ? ["side-1"] : []);
        client.Topics.State.SideChatsOf("main-1").Count.ShouldBe(deleted ? 0 : 1);
    }

    [Fact]
    public async Task AnotherOpenedInItsPlace_OneNeverUsedIsDeleted()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        Open(client, "main-1");
        client.Dispatcher.Dispatch(new AddTopic(Side("side-1")));
        client.Dispatcher.Dispatch(new AddTopic(Side("side-2", held: 2)));
        client.Dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));

        client.Dispatcher.Dispatch(new OpenSideChat("main-1", "side-2"));

        await TestChat.Eventually(() => transport.Calls.Any(c => c.MethodName == "DeleteTopic"));
        client.Topics.State.OpenSideChat.ShouldNotBeNull().TopicId.ShouldBe("side-2");
        await TestChat.Eventually(() => client.Topics.State.SideChatsOf("main-1").Count == 1);
    }

    // A tapped notification of a reply given in one: the hub has yet to say what side chats there are.
    [Fact]
    public async Task ASideChatNamedAsItsMainChatIsOpened_IsOpenedOnceTheyAreKnown()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetSideChats", new TopicPage([TestChat.SideChat("side-1", "main-1")], null));
        client.Dispatcher.Dispatch(new TopicsLoaded([MainChat("main-1")]));

        client.Dispatcher.Dispatch(new SelectTopic("main-1", SideChatId: "side-1"));

        await TestChat.Eventually(() => client.Topics.State.OpenSideChat?.TopicId == "side-1");
        await TestChat.Eventually(() => transport.Calls.Any(c =>
            c.MethodName == "StartSession" && c.Arguments.Contains("side-1")));
    }

    [Fact]
    public async Task LiveAgain_TheSideChatOnScreenIsTakenUpAgain_AndTheListOfThemRead()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        Open(client, "main-1");
        client.Dispatcher.Dispatch(new AddTopic(Side("side-1", held: 2)));
        client.Dispatcher.Dispatch(new OpenSideChat("main-1", "side-1"));
        await Eventually.Settle();
        var ordinary = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var back = ordinary();
            back.Answer("GetRankedTopicPage", new TopicPage([TestChat.Topic("main-1")], null));
            back.Answer("GetSideChats", new TopicPage([TestChat.SideChat("side-1", "main-1")], null));
            return back;
        };

        await client.LiveConnection.RenewAsync();

        await TestChat.Eventually(() => AskedAfter(client.Transport).Contains("side-1"));
        await TestChat.Eventually(() => client.Transport.Calls.Any(c =>
            c.MethodName == "StartSession" && c.Arguments.Contains("side-1")));
        client.Transport.Calls.ShouldContain(c => c.MethodName == "GetSideChats");
    }

    private static void Open(ScriptedChatClient client, string topicId)
    {
        client.Dispatcher.Dispatch(new TopicsLoaded([MainChat(topicId)]));
        client.Dispatcher.Dispatch(new SelectTopic(topicId));
    }

    private static void AnswerTheStart(FakeHubConnection transport, IReadOnlyList<AttachmentReference>? files = null) =>
        transport.Answer("StartSideChat", arguments => Started(arguments, files ?? []));

    private static StartedSideChat Started(IReadOnlyList<object?> asked, IReadOnlyList<AttachmentReference> files) =>
        new(TestChat.SideChat((string)asked[3]!, (string)asked[1]!) with { Name = (string)asked[4]! }, files);

    private static IEnumerable<object?> AskedAfter(FakeHubConnection transport) =>
        transport.Calls.Where(c => c.MethodName == "GetStreamState").Select(c => c.Arguments[0]);

    private static StoredTopic MainChat(string topicId) => StoredTopic.FromMetadata(TestChat.Topic(topicId));

    private static StoredTopic Side(string topicId, int held = 0) =>
        StoredTopic.FromMetadata(TestChat.SideChat(topicId, "main-1") with { MessageCount = held });

    private static AttachmentReference File(string id) =>
        new() { Id = id, FileName = "photo.png", MediaType = "image/png", SizeBytes = 4 };
}
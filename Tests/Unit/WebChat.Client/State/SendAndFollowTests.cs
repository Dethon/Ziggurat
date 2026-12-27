using System.Net.WebSockets;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.State;

// A page hands a turn to the hub in one call, does what the answer says, and follows the reply as every other page
// on the conversation does. Over the whole client, with only the transport scripted.
public sealed class SendAndFollowTests
{
    private static readonly AttachmentReference _photo = new()
    {
        Id = "7-42/abc",
        FileName = "photo.png",
        MediaType = "image/png",
        SizeBytes = 4
    };

    [Fact]
    public async Task ASendTheHubStarts_IsDrawnOnce_AndItsReplyIsFollowedOnTheTopicsStream()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        var reply = new GatedChatStream { Opening = null };
        transport.StartsSends(reply);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await ShowsAsRunningAsync(client);
        reply.Write(new ChatStreamMessage { Content = "Hi", MessageId = "m-1" });
        reply.Write(new ChatStreamMessage { IsComplete = true, MessageId = "m-1" });
        reply.Release();
        await IsIdleAsync(client);
        Shown(client).ShouldBe(["user: hello", "assistant: Hi"]);
        transport.Sends.ShouldHaveSingleItem().Message.ShouldBe("hello");
        ((StreamSeen)transport.Calls.Single(call => call.MethodName == "ResumeStreamFrom").Arguments[1]!).Stream.ShouldBe(1);
    }

    // What the hub answered is on screen before anything more is asked of it: the reply can be stopped at once.
    [Fact]
    public async Task ASendTheHubStarts_IsShownAsRunning_BeforeItsStreamIsAskedAfter()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        transport.Answer("GetStreamState", new TaskCompletionSource<StreamState?>().Task);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await ShowsAsRunningAsync(client);
    }

    // One lock for every conversation held a send back until the first word of another one's reply.
    [Fact]
    public async Task ATurnTheHubHasNotAnswered_HoldsBackNoOtherConversation()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        transport.Answer("SendTurn", args => ((TurnRequest)args[0]!).TopicId == "topic-1"
            ? new TaskCompletionSource<SendReceipt>().Task
            : Task.FromResult(new SendReceipt(SendOutcome.Started, Stream: 2)));
        client.Dispatcher.Dispatch(new ContinueReply("topic-1"));
        await TestChat.Eventually(() => transport.Sends.Count == 1);

        client.Dispatcher.Dispatch(new SendMessage("topic-2", "elsewhere"));

        await TestChat.Eventually(() => transport.Sends.Any(turn => turn.TopicId == "topic-2"));
    }

    [Fact]
    public async Task TwoSendsInOneConversation_ReachTheHubInTheirOrder()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        var first = new TaskCompletionSource<SendReceipt>();
        transport.Answer("SendTurn", args => ((TurnRequest)args[0]!).Message == "first"
            ? first.Task
            : Task.FromResult(new SendReceipt(SendOutcome.Queued, Stream: 1)));
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await TestChat.Eventually(() => transport.Sends.Count == 1);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));
        await Eventually.Settle();

        transport.Sends.Count.ShouldBe(1);
        Shown(client).ShouldBe(["user: first"]);
        first.SetResult(new SendReceipt(SendOutcome.Started, Stream: 1));
        await TestChat.Eventually(() => transport.Sends.Count == 2);
        await Eventually.Settle();
        Shown(client).ShouldBe(["user: first"]);
    }

    // Drawn as sent on a page that had not heard another member's reply start: it waits in the queue, where every
    // page shows it, and leaves the conversation until its turn starts.
    [Fact]
    public async Task ASendTheHubQueues_LeavesTheConversation_AndIsDrawnInItsPlaceAsItsTurnStarts()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        var reply = new GatedChatStream { Opening = null };
        transport.Runs("topic-1", reply, 7,
            new ChatStreamMessage { Content = "dinner?", UserMessage = new UserMessageInfo("marta", null, "Marta", "marta-1") },
            new ChatStreamMessage { Content = "Soup", MessageId = "m-1" });
        transport.QueuesSends(behind: 7);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "and dessert"));

        await TestChat.Eventually(() => Shown(client).SequenceEqual(["user: dinner?"]));
        reply.Write(new ChatStreamMessage { Content = " it is", MessageId = "m-1" });
        reply.Write(new ChatStreamMessage { IsComplete = true, MessageId = "m-1" });
        reply.Write(HubSends.MessageOf(transport.Sends.Single()));
        reply.Write(new ChatStreamMessage { Content = "Flan", MessageId = "m-2" });
        reply.Release();
        await IsIdleAsync(client);
        Shown(client).ShouldBe(["user: dinner?", "assistant: Soup it is", "user: and dessert", "assistant: Flan"]);
    }

    [Fact]
    public async Task ASendTheHubRefuses_IsTakenOffThePage_AndItsWordsAndFilesGoBack_WithTheReason()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new AttachmentPicked("topic-1", new ComposerAttachment
        {
            LocalId = "f1",
            FileName = _photo.FileName,
            MediaType = _photo.MediaType,
            SizeBytes = 4,
            Status = AttachmentStatus.Ready,
            Reference = _photo
        }));
        transport.RefusesSends(TopicRefusals.SignedOut);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello");
        transport.Sends.Single().Attachments.ShouldBe([_photo]);
        Shown(client).ShouldBeEmpty();
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(TopicRefusals.SignedOut);
        client.Composer.State.For("topic-1").ShouldHaveSingleItem().Reference.ShouldBe(_photo);
        client.Streaming.State.StreamingTopics.ShouldBeEmpty();
    }

    // The answer can be ten seconds away, and the person elsewhere by then: one conversation's words in front of
    // what is typed in another are one Enter from being sent to the wrong people.
    [Fact]
    public async Task WordsGivenBackOnceThePersonMovedOn_WaitForThemInTheirOwnConversation()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        var answer = new TaskCompletionSource<SendReceipt>();
        transport.Answer("SendTurn", answer.Task);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello", [_photo]));
        await TestChat.Eventually(() => transport.Sends.Count == 1);

        client.Dispatcher.Dispatch(new SelectTopic("topic-2"));
        answer.SetResult(SendReceipt.Refused(TopicRefusals.SignedOut));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Any());
        await Eventually.Settle();
        client.Composer.State.Handed.ShouldBeNull();
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello");
        client.Composer.State.For("topic-1").ShouldHaveSingleItem().Reference.ShouldBe(_photo);
    }

    // A conversation that is gone has no composer to wait for, and the words are the person's all the same. Its
    // files went with it.
    [Fact]
    public async Task WordsSentIntoAConversationThatIsGone_GoToTheComposerOnScreen()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        var answer = new TaskCompletionSource<SendReceipt>();
        transport.Answer("SendTurn", answer.Task);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello", [_photo]));
        await TestChat.Eventually(() => transport.Sends.Count == 1);
        client.Dispatcher.Dispatch(new SelectTopic("topic-2"));

        answer.SetResult(SendReceipt.Refused(TopicRefusals.NoSuchConversation));

        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello");
        client.Composer.State.For("topic-2").ShouldBeEmpty();
    }

    // The connection went between the send and its answer, which says nothing of whether the hub took it: asked
    // again under the same id, the hub answers as it did.
    [Fact]
    public async Task ASendWhoseAnswerWasLost_IsAskedAgainUnderTheSameId_OnceTheConnectionIsBack()
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        var reply = new GatedChatStream();
        LosesTheAnswer(client, lost, onceBack: back => back.StartsSends(reply));

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");
        client.Transport.Sends.Single().SentAs.ShouldBe(lost.Sends.Single().SentAs);
        client.Transport.Calls.Select(call => call.MethodName).Where(name => name is "StartSession" or "SendTurn")
            .ShouldBe(["StartSession", "SendTurn"]);
        Shown(client).ShouldBe(["user: hello"]);
        client.Toasts.State.Toasts.ShouldBeEmpty();
        reply.Release();
    }

    // "Queued" is what the hub answered the first time: its turn may have started since, and the page reads where
    // it stands as it comes back.
    [Fact]
    public async Task ASendAskedAgain_AnsweredQueued_IsNotTakenOffThePageThatShowsItRunning()
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        var reply = new GatedChatStream();
        LosesTheAnswer(client, lost, onceBack: back =>
        {
            back.Runs("topic-1", reply, 8, HubSends.MessageOf(lost.Sends.Single()));
            back.QueuesSends(behind: 7);
        });

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");
        Shown(client).ShouldBe(["user: hello"]);
        reply.Release();
    }

    // Only the conversation on screen is read again as the connection comes back.
    [Fact]
    public async Task ASendAskedAgain_AnsweredQueued_OnceThePersonMovedOn_LeavesTheConversation()
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        LosesTheAnswer(client, lost, onceBack: back =>
        {
            client.Dispatcher.Dispatch(new SelectTopic("topic-2"));
            back.QueuesSends(behind: 7);
        });

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => client.Transport != lost && client.Transport.Sends.Count == 1);
        await TestChat.Eventually(() => Shown(client).Count == 0);
    }

    // The connection went before the hub was asked at all: its one answer is the first.
    [Fact]
    public async Task ASendFirstAskedOnceTheConnectionIsBack_AnsweredQueued_LeavesTheConversation()
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        var ordinary = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var back = ordinary();
            back.QueuesSends(behind: 7);
            return back;
        };
        client.GoNotLive();

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => client.Transport != lost && client.Transport.Sends.Count == 1);
        await TestChat.Eventually(() => Shown(client).Count == 0);
        lost.Sends.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASendWhoseAnswerWasLost_AndTheConnectionStaysAway_GoesBackToTheComposer()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        transport.Answer("SendTurn", _ =>
        {
            client.LoseTheServer();
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        });

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await client.GiveUpHoldingAsync();

        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello");
        Shown(client).ShouldBeEmpty();
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(NotLiveToast.Message);
    }

    // Answered in milliseconds, the reply was over before the page asked after it: it comes with the conversation.
    [Fact]
    public async Task AReplyOverBeforeItIsFollowed_IsReadFromTheHistory()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        transport.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)
        [
            new ChatHistoryMessage(null, "user", "hello", "fran", null, EntryId: "e1"),
            new ChatHistoryMessage("m-1", "assistant", "Hi", null, null, EntryId: "e2")
        ]);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => Shown(client).SequenceEqual(["user: hello", "assistant: Hi"]));
        await IsIdleAsync(client);
    }

    // A hub that could not say where the reply is has not said it is over: it is asked again, with nothing done.
    [Fact]
    public async Task AReplyTheHubCouldNotSpeakOf_IsAskedAfterAgain()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        var reply = new GatedChatStream();
        var asked = 0;
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        transport.Answer("SendTurn", args =>
        {
            transport.Runs("topic-1", reply, 1, HubSends.MessageOf((TurnRequest)args[0]!));
            var answers = transport.AnswerTo("GetStreamState");
            transport.Answer("GetStreamState", state => Interlocked.Increment(ref asked) == 1
                ? throw new HubException("the store timed out")
                : answers(state));
            return new SendReceipt(SendOutcome.Started, Stream: 1);
        });

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => Volatile.Read(ref asked) == 1);
        client.Streaming.State.StreamingTopics.ShouldContain("topic-1");
        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");
        reply.Release();
        await IsIdleAsync(client);
    }

    // A turn the agent refused before it ran is kept before it is told, for a page that follows too late.
    [Fact]
    public async Task ARefusalOverBeforeItIsFollowed_IsReadFromTheHistory_AndDrawnOnce()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        transport.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)
        [
            new ChatHistoryMessage(null, "user", "hello", "fran", null, EntryId: "e1"),
            new ChatHistoryMessage(null, "assistant", "This agent is gone.", null, null, IsError: true, EntryId: "e2")
        ]);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => Shown(client).SequenceEqual(["user: hello", "assistant: This agent is gone."]));
        client.Messages.State.MessagesByTopic["topic-1"][^1].IsError.ShouldBeTrue();
        await client.Service<StreamResumeService>().CatchUpWithHistoryAsync(client.Topics.State.Find("topic-1")!);
        Shown(client).ShouldBe(["user: hello", "assistant: This agent is gone."]);
    }

    // The hub ends one stream and begins the next while the page still reads the first one's last words: the push
    // that says so found the topic held, and nobody asked after the second reply.
    [Fact]
    public async Task AReplyStartedWhileTheOneBeforeItIsStillRead_IsFollowedNext()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        var first = new GatedChatStream();
        transport.StartsSends(first);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");
        var second = new GatedChatStream { Opening = new ChatStreamMessage { Content = "Soup", MessageId = "m-2" } };
        transport.Runs("topic-1", second, 2,
            new ChatStreamMessage { Content = "dinner?", UserMessage = new UserMessageInfo("marta", null, "Marta", "marta-1") });

        transport.Raise("OnStreamStarted", new StreamStartedNotification("topic-1", Stream: 2));
        first.Release();

        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "Soup");
        Shown(client).ShouldBe(["user: hello", "assistant: thinking", "user: dinner?"]);
        second.Release();
    }

    // Every wait for an answer is a round trip a phone's person sees before the reply's first words.
    [Fact]
    public async Task AReplyIsAskedAfter_InOneRoundTrip()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        transport.Answer("GetStreamState", new TaskCompletionSource<StreamState?>().Task);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => transport.Calls.Any(call => call.MethodName == "GetPendingApprovalForTopic"));
        transport.Calls.Select(call => call.MethodName).SkipWhile(name => name != "GetStreamState")
            .ShouldBe(["GetStreamState", "GetPendingQuestionsForTopic", "GetPendingApprovalForTopic"]);
    }

    // The push of a reply's start reaches its sender too, and it is the one the answer to the send named.
    [Fact]
    public async Task ThePushOfAStartThePageFollowsAlready_AsksNothingMore()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");

        transport.Raise("OnStreamStarted", new StreamStartedNotification("topic-1", Stream: 1));
        reply.Release();
        await IsIdleAsync(client);
        transport.Raise("OnStreamStarted", new StreamStartedNotification("topic-1", Stream: 1));
        await Eventually.Settle();

        transport.Calls.Count(call => call.MethodName == "GetStreamState").ShouldBe(1);
    }

    // Nothing was drawn for either and no words are the person's to have back.
    [Fact]
    public async Task ARerollTheHubRefuses_SaysWhy_AndLeavesThePageAndTheComposerAlone()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1", [new ChatMessageModel { Role = "user", Content = "hello", EntryId = "u1" }]));
        transport.RefusesSends(TopicRefusals.ReplyRunning);

        client.Dispatcher.Dispatch(new SendRerun("topic-1", "hello", [], "u1", new AgentConfigPatch { Model = "other/model" }));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Any(toast => toast.Message == TopicRefusals.ReplyRunning));
        transport.Sends.Single().ShouldSatisfyAllConditions(
            turn => turn.RerunOf.ShouldBe("u1"),
            turn => turn.ConfigPatch.ShouldBe(new AgentConfigPatch { Model = "other/model" }));
        Shown(client).ShouldBe(["user: hello"]);
        client.Composer.State.Handed.ShouldBeNull();
    }

    // As the send goes out the connection dies under it, and the next one is scripted as `onceBack` says.
    private static void LosesTheAnswer(ScriptedChatClient client, FakeHubConnection transport, Action<FakeHubConnection> onceBack)
    {
        var ordinary = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var back = ordinary();
            onceBack(back);
            return back;
        };
        transport.Answer("SendTurn", _ =>
        {
            client.GoNotLive();
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        });
    }

    private static Task ShowsAsRunningAsync(ScriptedChatClient client) =>
        TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));

    private static Task IsIdleAsync(ScriptedChatClient client) =>
        TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));

    private static IReadOnlyList<string> Shown(ScriptedChatClient client) =>
    [
        .. client.Messages.State.MessagesByTopic.GetValueOrDefault("topic-1", [])
            .Select(message => $"{message.Role}: {message.Content}")
    ];

    private static async Task<FakeHubConnection> SeededAsync(ScriptedChatClient client)
    {
        var transport = await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        client.Dispatcher.Dispatch(new TopicsLoaded(
        [
            StoredTopic.FromMetadata(TestChat.Topic("topic-1")),
            StoredTopic.FromMetadata(TestChat.Topic("topic-2", chatId: 11, threadId: 21))
        ]));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-2", []));
        return transport;
    }
}
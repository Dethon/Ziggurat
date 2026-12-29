using System.Net.WebSockets;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.Services;

// A turn from the press to what became of it: words in, outcome out, and what the page shows of it meanwhile. The
// reply is followed as every other page on the conversation follows it. Over the whole client, with only the
// transport scripted.
public sealed class TurnSenderTests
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

        var outcome = SendAsync(client, "hello");

        (await outcome).ShouldBe(TurnOutcome.Started);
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

        _ = SendAsync(client, "hello");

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
        _ = client.Service<TurnSender>().ContinueAsync("topic-1");
        await TestChat.Eventually(() => transport.Sends.Count == 1);

        _ = client.Service<TurnSender>().SendAsync("topic-2", "elsewhere");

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
        _ = SendAsync(client, "first");
        await TestChat.Eventually(() => transport.Sends.Count == 1);

        _ = SendAsync(client, "second");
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

        var outcome = SendAsync(client, "and dessert");

        (await outcome).ShouldBe(TurnOutcome.Queued);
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
        client.Dispatcher.Dispatch(Picked("f1", _photo));
        transport.RefusesSends(TopicRefusals.SignedOut);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));

        var outcome = SendAsync(client, "hello");

        (await outcome).ShouldBe(TurnOutcome.Refused);
        client.Composer.State.Handed!.Text.ShouldBe("hello");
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
        _ = SendAsync(client, "hello", [_photo]);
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
        _ = SendAsync(client, "hello", [_photo]);
        await TestChat.Eventually(() => transport.Sends.Count == 1);
        client.Dispatcher.Dispatch(new SelectTopic("topic-2"));

        answer.SetResult(SendReceipt.Refused(TopicRefusals.NoSuchConversation));

        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello");
        client.Composer.State.For("topic-2").ShouldBeEmpty();
    }

    // Held for the connection, the words are for the conversation they were written in, listed or not: a search made
    // meanwhile, or a first page it is not on, says nothing of it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WordsHeldForTheConnection_AreSent_WhateverTheListShowsByThen(bool stillListed)
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        IReadOnlyList<TopicMetadata> listed =
            [.. stillListed ? [TestChat.Topic("topic-1")] : Array.Empty<TopicMetadata>(), TestChat.Topic("topic-2", 11, 21)];
        var ordinary = client.Factory.CreateBehavior;
        client.LoseTheServer();
        await lost.RaiseReconnectingAsync(null);
        var outcome = SendAsync(client, "hello");
        client.Composer.State.HeldFor("topic-1").ShouldBe("hello");

        client.Dispatcher.Dispatch(new SelectTopic("topic-2"));
        client.Dispatcher.Dispatch(new TopicsLoaded([.. listed.Select(StoredTopic.FromMetadata)]));
        client.Factory.CreateBehavior = () =>
        {
            var back = ordinary();
            back.Answer("GetRankedTopicPage", new TopicPage(listed, null));
            return back;
        };
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(500));

        (await outcome).ShouldBe(TurnOutcome.Started);
        client.Toasts.State.Toasts.ShouldBeEmpty();
        client.Transport.Sends.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            turn => turn.TopicId.ShouldBe("topic-1"),
            turn => turn.Message.ShouldBe("hello"));
    }

    // Unshared, or deleted, since this device kept its copy: there is no composer of its own for the words to wait
    // for, whether it is the read that is refused or the send.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WordsSentOntoTheDevicesCopyOfAConversationThatIsGone_GoToTheComposerOnScreen(bool onTheCopy)
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        if (onTheCopy)
        {
            client.Dispatcher.Dispatch(new ClearMessages("topic-1"));
            client.Dispatcher.Dispatch(new ConversationRestored("topic-1", [new ChatMessageModel { Role = "assistant", Content = "as kept" }]));
        }

        // The conversation is still being opened as the words go.
        transport.Answer("GetStreamState", new TaskCompletionSource<StreamState?>().Task);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        var refusal = new TaskCompletionSource();
        transport.Answer("GetHistoryOutline", _ => refused<IReadOnlyList<ChatHistoryMessage>>());
        transport.Answer("SendTurn", _ => refused<SendReceipt>());
        var outcome = SendAsync(client, "hello");
        client.Dispatcher.Dispatch(new SelectTopic("topic-2"));

        refusal.SetResult();

        (await outcome).ShouldBe(TurnOutcome.Refused);
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(TopicRefusals.NoSuchConversation);
        client.Composer.State.Handed!.Text.ShouldBe("hello");

        async Task<T> refused<T>()
        {
            await refusal.Task;
            throw new HubException($"An unexpected error occurred on the server. HubException: {TopicRefusals.NoSuchConversation}");
        }
    }

    // The history holds nothing of a turn still running: read for the send, it took the question and the reply so far
    // off the page until the resume drew them again.
    [Fact]
    public async Task WordsSentOntoTheDevicesCopy_WhileAReplyRuns_NeverTakeItOffThePage()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new ClearMessages("topic-1"));
        client.Dispatcher.Dispatch(new ConversationRestored("topic-1",
        [
            new ChatMessageModel { Role = "user", Content = "dinner?", SenderId = "fran" },
            new ChatMessageModel { Role = "assistant", Content = "Soup", MessageId = "m-1" }
        ]));
        var reply = new GatedChatStream { Opening = null };
        transport.Runs("topic-1", reply, 7,
            new ChatStreamMessage { Content = "dinner?", UserMessage = new UserMessageInfo("fran", null, "Fran", "fran-1") },
            new ChatStreamMessage { Content = "Soup and bread", MessageId = "m-1" });
        transport.QueuesSends(behind: 7);
        var state = new TaskCompletionSource();
        var running = transport.AnswerTo("GetStreamState");
        transport.Answer("GetStreamState", args => told(args));
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        var shown = new List<string>();
        using var watching = client.Messages.StateObservable.Subscribe(_ =>
        {
            lock (shown)
            {
                shown.Add(string.Join(" / ", Shown(client)));
            }
        });

        (await SendAsync(client, "and dessert")).ShouldBe(TurnOutcome.Queued);
        await Eventually.Settle();
        state.SetResult();

        await TestChat.Eventually(() => Shown(client).Contains("user: dinner?") && client.Streaming.State.StreamingTopics.Contains("topic-1"));
        lock (shown)
        {
            shown.ShouldAllBe(page => page.StartsWith("user: dinner? / assistant: Soup"));
        }

        await TestChat.Eventually(() => Shown(client).SequenceEqual(["user: dinner?", "assistant: Soup and bread"]));
        reply.Release();

        async Task<StreamState?> told(object?[] args)
        {
            await state.Task;
            return (StreamState?)running(args);
        }
    }

    // Drawn once with the conversation as the hub has it, the same words said before notwithstanding.
    [Fact]
    public async Task WordsSentOntoTheDevicesCopy_AreDrawnWithTheConversationTheHubHas()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new ClearMessages("topic-1"));
        client.Dispatcher.Dispatch(new ConversationRestored("topic-1", [new ChatMessageModel { Role = "user", Content = "ok", SenderId = "fran" }]));
        transport.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)
        [
            new ChatHistoryMessage(null, "user", "ok", "fran", null, EntryId: "e1"),
            new ChatHistoryMessage("m-0", "assistant", "Noted.", null, null, EntryId: "e2")
        ]);
        var reply = new GatedChatStream();
        transport.StartsSends(reply);

        (await SendAsync(client, "ok")).ShouldBe(TurnOutcome.Started);

        await TestChat.Eventually(() => Shown(client).SequenceEqual(["user: ok", "assistant: Noted.", "user: ok"]));
        client.Messages.State.RestoredTopics.ShouldBeEmpty();
        reply.Release();
        await IsIdleAsync(client);
    }

    // The page knows it is not live: the words are said to wait, and are drawn nowhere until they can go.
    [Fact]
    public async Task WordsHeldForTheConnection_AreSaidToWait_ThenDrawnAsTheyGo()
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        var ordinary = client.Factory.CreateBehavior;
        client.LoseTheServer();
        await lost.RaiseReconnectingAsync(null);

        var outcome = SendAsync(client, "hello");

        client.Composer.State.HeldFor("topic-1").ShouldBe("hello");
        client.Composer.State.HeldFor("topic-2").ShouldBeNull();
        Shown(client).ShouldBeEmpty();
        client.Factory.CreateBehavior = ordinary;
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(500));
        (await outcome).ShouldBe(TurnOutcome.Started);
        client.Composer.State.HeldFor("topic-1").ShouldBeNull();
        Shown(client).ShouldBe(["user: hello"]);
    }

    // Asked for before the wait: what is added to the composer during it is for the next message.
    [Fact]
    public async Task FilesLeaveTheComposerAtThePress_AndOnePickedWhileTheWordsWaitStays()
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        client.Dispatcher.Dispatch(Picked("f1", _photo));
        var ordinary = client.Factory.CreateBehavior;
        client.LoseTheServer();
        await lost.RaiseReconnectingAsync(null);

        var outcome = SendAsync(client, "hello");
        client.Composer.State.For("topic-1").ShouldBeEmpty();
        client.Dispatcher.Dispatch(Picked("f2", _photo with { Id = "7-42/later" }));
        client.Factory.CreateBehavior = ordinary;
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(500));

        (await outcome).ShouldBe(TurnOutcome.Started);
        client.Transport.Sends.ShouldHaveSingleItem().Attachments.ShouldBe([_photo]);
        client.Composer.State.For("topic-1").ShouldHaveSingleItem().LocalId.ShouldBe("f2");
    }

    // The first still waits out its hold's delay as the connection comes back, and the second needs no hold.
    [Fact]
    public async Task WordsSentAsTheConnectionComesBack_GoAfterTheOnesHeldForIt()
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        var ordinary = client.Factory.CreateBehavior;
        client.LoseTheServer();
        await lost.RaiseReconnectingAsync(null);
        var first = SendAsync(client, "first");
        await client.Clock.WaitForLiveAsync(SendHold.RetryDelay);
        client.Factory.CreateBehavior = ordinary;
        client.Dispatcher.Dispatch(new ConnectionConnected());

        var second = SendAsync(client, "second");

        await Eventually.Settle();
        client.Factory.Created.SelectMany(connection => connection.Sends).ShouldBeEmpty();
        await client.Clock.AdvancePastAsync(SendHold.RetryDelay);
        (await Task.WhenAll(first, second)).ShouldBe([TurnOutcome.Started, TurnOutcome.Started]);
        client.Factory.Created.SelectMany(connection => connection.Sends).Select(turn => turn.Message).ShouldBe(["first", "second"]);
    }

    // A conversation the page knows nothing of has no composer for the words to wait in.
    [Fact]
    public async Task WordsForAConversationThePageDoesNotKnow_GoToTheComposerOnScreen()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-2"));

        (await client.Service<TurnSender>().SendAsync("topic-gone", "hello")).ShouldBe(TurnOutcome.Refused);
        (await client.Service<TurnSender>().ContinueAsync("topic-gone")).ShouldBe(TurnOutcome.Refused);

        client.Composer.State.Handed!.Text.ShouldBe("hello");
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(TopicRefusals.NoSuchConversation);
        transport.Sends.ShouldBeEmpty();
    }

    // Nothing of the conversation exists, so there is nothing to show and the words are still the person's.
    [Fact]
    public async Task WordsForANewConversationTheHubRefuses_SaySo_AndGoBack()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        transport.Answer("StartSession", false);

        (await client.Service<TurnSender>().SendAsync(null, "hello")).ShouldBe(TurnOutcome.Refused);

        client.Composer.State.Handed!.Text.ShouldBe("hello");
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(TopicRefusals.NoSuchConversation);
        client.Topics.State.Topics.Select(topic => topic.TopicId).ShouldBe(["topic-1", "topic-2"], ignoreOrder: true);
        transport.Calls.ShouldNotContain(call => call.MethodName == "SaveTopic" || call.MethodName == "SendTurn");
    }

    // An open conversation whose row left the list — archived, filtered out, or another list is shown — is still the
    // one on screen.
    [Fact]
    public async Task WordsInAnOpenConversationWithNoRow_AreSent()
    {
        await using var client = new ScriptedChatClient();
        await SeededAsync(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([]));

        (await SendAsync(client, "hello")).ShouldBe(TurnOutcome.Started);

        Shown(client).ShouldBe(["user: hello"]);
    }

    // A reroll answers the message already shown again, on the model it was asked on, and Continue carries on the
    // reply already there: neither draws anything of its own.
    [Fact]
    public async Task ARerollAndAContinue_AskForWhatIsShownAlready_AndDrawNothing()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1", [new ChatMessageModel { Role = "user", Content = "hello", EntryId = "u1" }]));
        var patch = new AgentConfigPatch { Model = "other/model" };

        (await client.Service<TurnSender>().RerunAsync("topic-1", "hello", "u1", patch, [])).ShouldBe(TurnOutcome.Started);
        await IsIdleAsync(client);
        (await client.Service<TurnSender>().ContinueAsync("topic-1")).ShouldBe(TurnOutcome.Started);

        transport.Sends.Select(turn => (turn.Message, turn.RerunOf, turn.ConfigPatch, turn.Continuation)).ShouldBe(
            [("hello", "u1", patch, false), ("", null, null, true)]);
        Shown(client).ShouldBe(["user: hello"]);
    }

    // A retry goes as any words do, naming the message whose place it takes.
    [Fact]
    public async Task ARetry_NamesTheMessageItSaysAgain()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);

        (await client.Service<TurnSender>().SendAsync("topic-1", "hello", [], retryOf: "u1")).ShouldBe(TurnOutcome.Started);
        await IsIdleAsync(client);
        (await client.Service<TurnSender>().SendAsync("topic-1", "hello", [])).ShouldBe(TurnOutcome.Started);

        transport.Sends.Select(turn => turn.RetryOf).ShouldBe(["u1", null]);
    }

    // A retry that came to nothing is in the composer, and still says the failed message again: sent as any words are,
    // that one came back beside them once the page read the conversation again. Words changed there are others.
    [Theory]
    [InlineData("hello", "u1")]
    [InlineData("hello again", null)]
    public async Task ARetryGivenBack_StillNamesTheMessage_WhenItIsSentFromTheComposer(string words, string? named)
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        var starts = transport.AnswerTo("SendTurn");
        transport.Answer("SendTurn", new SendReceipt(SendOutcome.Refused, Refusal: "Not now."));
        (await client.Service<TurnSender>().SendAsync("topic-1", "hello", [_photo], retryOf: "u1")).ShouldBe(TurnOutcome.Refused);
        client.Composer.State.Handed!.Text.ShouldBe("hello");
        transport.Answer("SendTurn", starts);

        (await SendAsync(client, words)).ShouldBe(TurnOutcome.Started);

        transport.Sends[^1].RetryOf.ShouldBe(named);
        transport.Sends[^1].Attachments.ShouldBe([_photo]);
    }

    // The hub had taken the send whose answer was lost, and its turn failed: a Retry of it is another send, where under
    // the lost one's id the hub answered as it had then, and nothing ran.
    [Fact]
    public async Task ARetryOfASendWhoseAnswerWasLost_GoesUnderAnIdOfItsOwn()
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        var ordinary = client.Factory.CreateBehavior;
        lost.Answer("SendTurn", _ =>
        {
            client.LoseTheServer();
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        });
        var outcome = SendAsync(client, "hello", []);
        await client.GiveUpHoldingAsync();
        (await outcome).ShouldBe(TurnOutcome.NeverSent);
        client.Factory.CreateBehavior = () =>
        {
            var back = ordinary();
            back.Answer("GetRankedTopicPage", new TopicPage([TestChat.Topic("topic-1")], null));
            return back;
        };

        (await client.Service<TurnSender>().SendAsync("topic-1", "hello", [], retryOf: "e1")).ShouldBe(TurnOutcome.Started);

        client.Transport.Sends.Single().SentAs.ShouldNotBe(lost.Sends[0].SentAs);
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

        var outcome = SendAsync(client, "hello");

        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");
        client.Transport.Sends.Single().SentAs.ShouldBe(lost.Sends.Single().SentAs);
        client.Transport.Calls.Select(call => call.MethodName).Where(name => name is "StartSession" or "SendTurn")
            .ShouldBe(["StartSession", "SendTurn"]);
        Shown(client).ShouldBe(["user: hello"]);
        client.Toasts.State.Toasts.ShouldBeEmpty();
        (await outcome).ShouldBe(TurnOutcome.Started);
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

        _ = SendAsync(client, "hello");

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

        _ = SendAsync(client, "hello");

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

        _ = SendAsync(client, "hello");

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

        var outcome = SendAsync(client, "hello");
        await client.GiveUpHoldingAsync();

        (await outcome).ShouldBe(TurnOutcome.NeverSent);
        client.Composer.State.Handed!.Text.ShouldBe("hello");
        Shown(client).ShouldBeEmpty();
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(NotLiveToast.Message);
    }

    // The words are back in the composer and nobody knows whether the hub has them. Sent again they are the same
    // message, which a hub that took it runs once; not once the page has seen it arrive, when they are said again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WordsGivenBackUnanswered_SentAgain_AreTheSameMessage_UnlessItIsKnownToHaveArrived(bool arrived)
    {
        await using var client = new ScriptedChatClient();
        var lost = await SeededAsync(client);
        var ordinary = client.Factory.CreateBehavior;
        lost.Answer("SendTurn", _ =>
        {
            client.LoseTheServer();
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        });
        var outcome = SendAsync(client, "hello", [_photo]);
        await client.GiveUpHoldingAsync();
        (await outcome).ShouldBe(TurnOutcome.NeverSent);
        client.Factory.CreateBehavior = () =>
        {
            var back = ordinary();
            back.Answer("GetRankedTopicPage", new TopicPage([TestChat.Topic("topic-1")], null));
            return back;
        };
        var sent = lost.Sends[0].SentAs;
        if (arrived)
        {
            client.Dispatcher.Dispatch(new MessagesLoaded("topic-1",
                [new ChatMessageModel { Role = "user", Content = "hello", EntryId = "e1", CorrelationId = sent }]));
        }

        (await SendAsync(client, "another")).ShouldBe(TurnOutcome.Started);
        (await SendAsync(client, "hello", [_photo with { Id = "7-42/other" }])).ShouldBe(TurnOutcome.Started);
        (await SendAsync(client, "hello", [_photo with { FileName = "the same.png" }])).ShouldBe(TurnOutcome.Started);
        (await SendAsync(client, "hello", [_photo])).ShouldBe(TurnOutcome.Started);

        client.Transport.Sends.Select(turn => turn.SentAs == sent).ShouldBe([false, false, !arrived, false]);
    }

    // Answered in milliseconds, the reply was over before the page asked after it: it comes with the conversation.
    [Fact]
    public async Task AReplyOverBeforeItIsFollowed_IsReadFromTheHistory()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        transport.Keeps(
            new ChatHistoryMessage(null, "user", "hello", "fran", null, EntryId: "e1"),
            new ChatHistoryMessage("m-1", "assistant", "Hi", null, null, EntryId: "e2"));

        _ = SendAsync(client, "hello");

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

        _ = SendAsync(client, "hello");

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
        transport.Keeps(
            new ChatHistoryMessage(null, "user", "hello", "fran", null, EntryId: "e1"),
            new ChatHistoryMessage(null, "assistant", "This agent is gone.", null, null, IsError: true, EntryId: "e2"));

        _ = SendAsync(client, "hello");

        await TestChat.Eventually(() => Shown(client).SequenceEqual(["user: hello", "assistant: This agent is gone."]));
        client.Messages.State.MessagesByTopic["topic-1"][^1].IsError.ShouldBeTrue();
        await client.Service<ConversationReads>().CatchUpAsync(client.Topics.State.Find("topic-1")!);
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
        _ = SendAsync(client, "hello");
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

        _ = SendAsync(client, "hello");

        await TestChat.Eventually(() => transport.Calls.Any(call => call.MethodName == "GetPendingApprovalsForTopic"));
        transport.Calls.Select(call => call.MethodName).SkipWhile(name => name != "GetStreamState")
            .ShouldBe(["GetStreamState", "GetPendingQuestionsForTopic", "GetPendingApprovalsForTopic"]);
    }

    // The push of a reply's start reaches its sender too, and it is the one the answer to the send named.
    [Fact]
    public async Task ThePushOfAStartThePageFollowsAlready_AsksNothingMore()
    {
        await using var client = new ScriptedChatClient();
        var transport = await SeededAsync(client);
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        _ = SendAsync(client, "hello");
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

        var outcome = await client.Service<TurnSender>().RerunAsync(
            "topic-1", "hello", "u1", new AgentConfigPatch { Model = "other/model" }, []);

        outcome.ShouldBe(TurnOutcome.Refused);
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(TopicRefusals.ReplyRunning);
        transport.Sends.Single().ShouldSatisfyAllConditions(
            turn => turn.RerunOf.ShouldBe("u1"),
            turn => turn.ConfigPatch.ShouldBe(new AgentConfigPatch { Model = "other/model" }));
        Shown(client).ShouldBe(["user: hello"]);
        client.Composer.State.Handed.ShouldBeNull();
    }

    private static Task<TurnOutcome> SendAsync(
        ScriptedChatClient client, string words, IReadOnlyList<AttachmentReference>? attachments = null) =>
        client.Service<TurnSender>().SendAsync("topic-1", words, attachments);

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

    private static AttachmentPicked Picked(string localId, AttachmentReference file) => new("topic-1", new ComposerAttachment
    {
        LocalId = localId,
        FileName = file.FileName,
        MediaType = file.MediaType,
        SizeBytes = file.SizeBytes,
        Status = AttachmentStatus.Ready,
        Reference = file
    });

    private static StoredTopic Topic(string topicId, long chatId = 10, long threadId = 20) =>
        StoredTopic.FromMetadata(TestChat.Topic(topicId, chatId, threadId));

    private static async Task<FakeHubConnection> SeededAsync(ScriptedChatClient client)
    {
        var transport = await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        client.Dispatcher.Dispatch(new TopicsLoaded(
        [
            Topic("topic-1"),
            Topic("topic-2", 11, 21)
        ]));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-2", []));
        return transport;
    }
}
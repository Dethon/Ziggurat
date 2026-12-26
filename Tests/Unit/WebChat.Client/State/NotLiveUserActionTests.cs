using System.Net.WebSockets;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Question;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

// A call the user initiated raises one error toast when it could not be made. The toast store
// suppresses a repeat of the same message, so a resume with several failures is one toast.
public sealed class NotLiveUserActionTests
{
    [Fact]
    public async Task AMessageTyped_WhileNotLive_RaisesOneToastAndAddsNoMessage()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        SeedTopic(client);

        client.GoNotLive();
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Messages.State.MessagesByTopic.GetValueOrDefault("topic-1", []).ShouldBeEmpty();
    }

    // The send took the words out of the composer, and a session that could not be started sent them
    // nowhere: they go back where they were typed, as a stop's returned messages do. A renewal of the
    // connection (anybody's access changed in the household) lost a person's first message this way.
    [Fact]
    public async Task ANewConversation_StartedWhileNotLive_RaisesOneToastAddsNoTopicAndGivesItsWordsBack()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));

        LoseTheServer(client);
        client.Dispatcher.Dispatch(new SendMessage(null, "hello"));
        await GiveUpRebuildingAsync(client);

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Topics.State.Topics.ShouldBeEmpty();
        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello");
    }

    // A new topic is the hub's only once SaveTopic reaches it: no other call saves one. A save a renewal
    // cut off left the row on screen over a conversation no list would ever hold again, so the topic
    // is shown only once it is saved, and a send that could not save it gives its words back.
    [Fact]
    public async Task ANewConversation_WhoseSaveIsCutOff_ShowsNoTopicAndGivesItsWordsBack()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        CutOffTheSave(client, andTheServerIsLost: true);

        client.Dispatcher.Dispatch(new SendMessage(null, "hello"));
        await GiveUpRebuildingAsync(client);

        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello");
        client.Topics.State.Topics.ShouldBeEmpty();
        client.Transport.Calls.ShouldNotContain(c => c.MethodName == "SendMessage");
    }

    [Fact]
    public async Task AFilePickedIntoNoConversation_WhoseSaveIsCutOff_StartsNoTopic()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        CutOffTheSave(client, andTheServerIsLost: true);

        var starting = StartByAFileAsync(client);
        await GiveUpRebuildingAsync(client);

        (await starting).ShouldBeNull();
        client.Topics.State.Topics.ShouldBeEmpty();
    }

    // Started by a file or by words, a conversation is started one way: a renewal that cut the save off left
    // the file refused over a conversation the hub may have had.
    [Fact]
    public async Task AFilePickedIntoNoConversation_WhoseSaveARenewalCutOff_StartsItsTopicOnceLive()
    {
        await using var client = new ScriptedChatClient();
        var renewed = await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        CutOffTheSave(client);

        var started = await StartByAFileAsync(client);

        client.Topics.State.Topics.ShouldHaveSingleItem().TopicId.ShouldBe(started);
        renewed.Calls.Concat(client.Transport.Calls)
            .Where(c => c.MethodName == "SaveTopic")
            .Select(c => ((TopicMetadata)c.Arguments[0]!).TopicId)
            .ShouldBe([started, started]);
    }

    private static Task<string?> StartByAFileAsync(ScriptedChatClient client) =>
        client.Service<global::WebChat.Client.State.Composer.ComposerTopic>()
            .EnsureAsync(null, [new PickedFile("notes.txt", "text/plain", 5, _ => Task.FromResult<Stream>(new MemoryStream()))]);

    // A renewal cut the save off after the hub had it, so the person was told it had not gone through over a
    // conversation already saved, and sending again made a second. Starting and saving a topic whose id the
    // client chose are the same made once or twice, so both are made again once the connection is back, and
    // the words go out in that one conversation.
    [Fact]
    public async Task ANewConversation_WhoseSaveARenewalCutOff_IsSavedAgainOnceLive_AndItsWordsGoOutInIt()
    {
        await using var client = new ScriptedChatClient();
        var renewed = await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        CutOffTheSave(client);

        client.Dispatcher.Dispatch(new SendMessage(null, "hello"));

        await TestChat.Eventually(() => client.Transport != renewed
            && client.Transport.Calls.Any(c => c.MethodName == "SendMessage"));
        var saved = renewed.Calls.Concat(client.Transport.Calls)
            .Where(c => c.MethodName == "SaveTopic")
            .Select(c => ((TopicMetadata)c.Arguments[0]!).TopicId)
            .ToList();
        saved.Count.ShouldBe(2);
        saved.Distinct().ShouldHaveSingleItem();
        client.Topics.State.Topics.ShouldHaveSingleItem().TopicId.ShouldBe(saved[0]);
        client.Composer.State.Handed.ShouldBeNull();
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // Access changes come in bursts (an owner saving several people, a sibling test making three), and each
    // renews the connection: the save made again once live was cut off by the next renewal, and the words
    // were handed back over a conversation the hub may have held, where sending again made a second. It is
    // made again for as long as the connection keeps coming back.
    [Fact]
    public async Task ANewConversation_WhoseSaveTwoRenewalsInARowCutOff_IsSavedOnceLive_AndItsWordsGoOutInIt()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        CutOffTheSave(client);
        var ordinary = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            client.Factory.CreateBehavior = ordinary;
            var cutOffAgain = ordinary();
            CutOffTheSave(client, on: cutOffAgain);
            return cutOffAgain;
        };

        client.Dispatcher.Dispatch(new SendMessage(null, "hello"));

        await TestChat.Eventually(() => client.Transport.Calls.Any(c => c.MethodName == "SendMessage"));
        var saved = client.Factory.Created.SelectMany(c => c.Calls)
            .Where(c => c.MethodName == "SaveTopic")
            .Select(c => ((TopicMetadata)c.Arguments[0]!).TopicId)
            .ToList();
        saved.Count.ShouldBe(3);
        saved.Distinct().ShouldHaveSingleItem();
        client.Topics.State.Topics.ShouldHaveSingleItem().TopicId.ShouldBe(saved[0]);
        client.Composer.State.Handed.ShouldBeNull();
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // The renewal starts as the save goes out: the connection stops being live and the call fails on the wire.
    private static void CutOffTheSave(
        ScriptedChatClient client, bool andTheServerIsLost = false, FakeHubConnection? on = null) =>
        (on ?? client.Transport).Answer("SaveTopic", _ =>
        {
            if (andTheServerIsLost)
            {
                LoseTheServer(client);
            }
            else
            {
                client.GoNotLive();
            }

            throw new IOException("the connection was renewed");
        });

    // Not live, and no new connection starts: what giving the words back is for.
    private static void LoseTheServer(ScriptedChatClient client)
    {
        client.GoNotLive();
        client.Factory.CreateBehavior = () => new FakeHubConnection
        {
            StartBehavior = _ => throw new HttpRequestException("unreachable")
        };
    }

    // The rebuild gives up only after its retries, each parked on the fixture's clock.
    private static async Task GiveUpRebuildingAsync(ScriptedChatClient client)
    {
        var retry = TimeSpan.FromMilliseconds(500);
        await client.Clock.AdvancePastAsync(retry);
        await client.Clock.AdvancePastAsync(retry, previously: 1);
        await client.Clock.AdvancePastAsync(retry, previously: 2);
    }

    [Fact]
    public async Task AMessageToAConversationWhoseSessionCouldNotStart_GoesBackToTheComposer()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new TopicsLoaded(
            [StoredTopic.FromMetadata(TestChat.Topic("topic-1")), StoredTopic.FromMetadata(TestChat.Topic("topic-2"))]));

        client.GoNotLive();
        client.Dispatcher.Dispatch(new SendMessage("topic-2", "hello again"));

        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello again");
    }

    // Read from the hub before the words go onto the device's copy, so that read is part of the send.
    [Fact]
    public async Task AMessageOntoTheDevicesCopy_WhoseHistoryCouldNotBeRead_GoesBackToTheComposer()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(TestChat.Topic("topic-2"))]));
        client.Dispatcher.Dispatch(new ConversationRestored("topic-2", [new ChatMessageModel { Role = "assistant", Content = "as kept" }]));
        transport.Answer("GetHistoryOutline", _ => throw new IOException("the connection was renewed"));

        client.Dispatcher.Dispatch(new SendMessage("topic-2", "one more thing"));

        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "one more thing");
        client.Toasts.State.Toasts.ShouldHaveSingleItem().Message.ShouldBe(NotLiveToast.Message);
        transport.Calls.ShouldNotContain(c => c.MethodName == "SendMessage");
    }

    [Fact]
    public async Task ARerunAndAContinue_WhoseSessionCouldNotStart_SaySoAndAskNothing()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.GoNotLive();

        client.Dispatcher.Dispatch(new SendRerun("topic-1", "hello", [], "u1", null));
        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Dispatcher.Dispatch(new DismissToast(client.Toasts.State.Toasts.Single().Id));
        client.Dispatcher.Dispatch(new ContinueReply("topic-1"));
        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);

        transport.Calls.ShouldNotContain(c => c.MethodName == "SendRerun" || c.MethodName == "SendContinue");
    }

    // Refused is an answer, and not that the hub could not be reached: what was asked is asked of the hub all
    // the same, which says why on the reply.
    [Fact]
    public async Task AConversationTheHubRefusesASession_IsStillAskedWhatWasAsked()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("StartSession", false);
        SeedTopic(client);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => transport.Calls.Any(c => c.MethodName == "SendMessage"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Count == 0);
        client.Dispatcher.Dispatch(new SendRerun("topic-1", "hello", [], "u1", null));
        await TestChat.Eventually(() => transport.Calls.Any(c => c.MethodName == "SendRerun"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Count == 0);
        client.Dispatcher.Dispatch(new ContinueReply("topic-1"));
        await TestChat.Eventually(() => transport.Calls.Any(c => c.MethodName == "SendContinue"));

        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANewConversationTheHubRefuses_StartsNoTopicAndSaysNothing()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        transport.Answer("StartSession", false);

        client.Dispatcher.Dispatch(new SendMessage(null, "hello"));

        await TestChat.Eventually(() => transport.Calls.Any(c => c.MethodName == "StartSession"));
        await Tests.Eventually.Settle();
        client.Topics.State.Topics.ShouldBeEmpty();
        client.Toasts.State.Toasts.ShouldBeEmpty();
        transport.Calls.ShouldNotContain(c => c.MethodName == "SaveTopic" || c.MethodName == "SendMessage");
    }

    // A connection that keeps coming back only to be cut off is given up on, not tried for good.
    [Fact]
    public async Task ANewConversation_WhoseSaveEveryRenewalCutsOff_GivesItsWordsBack()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        CutOffTheSave(client);
        var ordinary = client.Factory.CreateBehavior;
        client.Factory.CreateBehavior = () =>
        {
            var cutOffAgain = ordinary();
            CutOffTheSave(client, on: cutOffAgain);
            return cutOffAgain;
        };

        client.Dispatcher.Dispatch(new SendMessage(null, "hello"));

        await TestChat.Eventually(() => client.Composer.State.Handed?.Text == "hello");
        client.Factory.Created.SelectMany(c => c.Calls).Count(c => c.MethodName == "SaveTopic").ShouldBe(6);
        client.Topics.State.Topics.ShouldBeEmpty();
    }

    // The second half of the same defect: the send goes through the enqueue call, and a false
    // from that means "there is no stream to enqueue onto". Not live must not read as false,
    // or the client opens a stream that has already failed and announces it.
    [Fact]
    public async Task AnEnqueue_ThatCouldNotBeMade_OpensNoNewStream()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var stream = new GatedChatStream();
        transport.Answer("SendMessage", _ => stream.Chunks());

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));

        client.GoNotLive();
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        transport.Calls.Count(call => call.MethodName == "SendMessage").ShouldBe(1);
        stream.Release();
    }

    [Fact]
    public async Task AServerAnsweringYesToTheEnqueue_StillOpensNoNewStream()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var stream = new GatedChatStream();
        transport.Answer("SendMessage", _ => stream.Chunks());
        transport.Answer("EnqueueMessage", true);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));

        await TestChat.Eventually(() => transport.Calls.Any(call => call.MethodName == "EnqueueMessage"));
        transport.Calls.Count(call => call.MethodName == "SendMessage").ShouldBe(1);
        client.Toasts.State.Toasts.ShouldBeEmpty();
        stream.Release();
    }

    // A hub stream touches the wire on its first pull, not when it is asked for, so a transport
    // that is already dead faults there. That is the same not-live window as any other call:
    // one toast, and no raw SignalR message left in the transcript as an error bubble.
    [Fact]
    public async Task ASend_WhoseStreamDiesOnOpen_RaisesTheNotLiveToastAndAddsNoErrorBubble()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var stream = new GatedChatStream
        {
            FaultOnOpen = new WebSocketException(WebSocketError.ConnectionClosedPrematurely)
        };
        transport.Answer("SendMessage", _ => stream.Chunks());

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Toasts.State.Toasts.Single().Message.ShouldBe(NotLiveToast.Message);
        client.Messages.State.MessagesByTopic
            .GetValueOrDefault("topic-1", [])
            .ShouldNotContain(message => message.IsError);
    }

    // The transport can die during the round trip: the state check passed, the invoke throws.
    // That is the same not-live window, so the user gets the same toast and keeps the row.
    [Fact]
    public async Task ADelete_WhoseTransportDiesMidCall_RaisesTheToastAndLeavesTheRow()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        transport.Answer("DeleteTopic", _ => throw new InvalidOperationException(
            "The 'InvokeCoreAsync' method cannot be called if the connection is not active"));

        client.Dispatcher.Dispatch(new RemoveTopic("topic-1", "agent-1", 10, 20));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Topics.State.Topics.Single().TopicId.ShouldBe("topic-1");
    }

    [Fact]
    public async Task ADelete_WhileLive_StillRemovesTheConversation()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);

        client.Dispatcher.Dispatch(new RemoveTopic("topic-1", "agent-1", 10, 20));

        await TestChat.Eventually(() => transport.Calls.Any(call => call.MethodName == "DeleteTopic"));
        await TestChat.Eventually(() => client.Topics.State.Topics.Count == 0);
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancel_ThatCouldNotBeMade_RaisesOneToastAndLeavesTheReplyRunning()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var stream = new GatedChatStream();
        transport.Answer("SendMessage", _ => stream.Chunks());
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await TestChat.Eventually(() => client.Streaming.State.StreamingTopics.Contains("topic-1"));

        client.GoNotLive();
        client.Dispatcher.Dispatch(new CancelStreaming("topic-1"));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Streaming.State.StreamingTopics.ShouldContain("topic-1");
        stream.Release();
    }

    [Fact]
    public async Task AnApprovalAnswered_WhileNotLive_LeavesThePromptOnScreen()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new ShowApproval("topic-1", new ToolApprovalRequestMessage("approval-1", [])));

        client.GoNotLive();
        await client.Service<ApprovalResponder>().RespondAsync("approval-1", ToolApprovalResult.Approved);

        client.Approvals.State.CurrentRequest?.ApprovalId.ShouldBe("approval-1");
        client.Toasts.State.Toasts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AQuestionAnswered_WhileNotLive_LeavesTheCardOnScreen()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        var questions = client.Service<QuestionStore>();
        client.Dispatcher.Dispatch(new ShowQuestion("topic-1", new QuestionAskedMessage("q1", "Which jam?")));

        client.GoNotLive();
        (await client.Service<QuestionResponder>().AnswerAsync("topic-1", "q1", "Plum")).ShouldBeFalse();

        questions.State.Pending.ShouldHaveSingleItem();
        client.Toasts.State.Toasts.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AQuestionAnswered_GoesToTheHubInThePersonsWords_AndItsCardGoes()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var questions = client.Service<QuestionStore>();
        client.Dispatcher.Dispatch(new ShowQuestion("topic-1", new QuestionAskedMessage("q1", "Which jam?")));
        transport.Answer("AnswerQuestion", true);

        (await client.Service<QuestionResponder>().AnswerAsync("topic-1", "q1", "Plum")).ShouldBeTrue();

        questions.State.Pending.ShouldBeEmpty();
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // Refused, and the hub alone knows why: a question it says still waits keeps its card, one it no
    // longer lists loses it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AQuestionTheHubRefuses_KeepsItsCardOnlyWhileTheHubSaysItStillWaits(bool stillWaits)
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        var questions = client.Service<QuestionStore>();
        var asked = new QuestionAskedMessage("q1", "Which jam?");
        client.Dispatcher.Dispatch(new ShowQuestion("topic-1", asked));
        transport.Answer("AnswerQuestion", false);
        transport.Answer("GetPendingQuestionsForTopic", (IReadOnlyList<QuestionAskedMessage>)(stillWaits ? [asked] : []));

        (await client.Service<QuestionResponder>().AnswerAsync("topic-1", "q1", "Plum")).ShouldBeFalse();

        questions.State.Pending.Count.ShouldBe(stillWaits ? 1 : 0);
    }

    // A server that refuses is live and has answered — the approval is no longer pending, so
    // the prompt goes away exactly as it does today.
    [Fact]
    public async Task AnApprovalTheServerRefuses_StillClearsThePrompt()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        client.Dispatcher.Dispatch(new ShowApproval("topic-1", new ToolApprovalRequestMessage("approval-1", [])));
        transport.Answer("RespondToApprovalAsync", false);

        await client.Service<ApprovalResponder>().RespondAsync("approval-1", ToolApprovalResult.Approved);

        client.Approvals.State.CurrentRequest.ShouldBeNull();
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    // Switching space is the user's own action. The join is what puts the browser in the
    // server's space group, so a not-live join must not clear the sidebar and validate a space
    // the server never joined — it says so and leaves the current space in place.
    [Fact]
    public async Task ASpaceSwitch_ThatCouldNotBeMade_RaisesOneToastAndKeepsTheCurrentSpace()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        SeedTopic(client);

        client.GoNotLive();
        await client.Service<SpaceEffect>().HandleSelectSpaceAsync("hearth");

        client.Toasts.State.Toasts.Count.ShouldBe(1);
        client.Topics.State.Topics.ShouldNotBeEmpty();
        client.Space.State.SpaceName.ShouldBe(SpaceState.Initial.SpaceName);
    }

    // Tapping a conversation is the user's own action too: a session that could not be started
    // opens a thread that answers nothing, so it says so and loads nothing.
    [Fact]
    public async Task AConversationTapped_WhileNotLive_RaisesOneToastAndLoadsNoHistory()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(TestChat.Topic("topic-1"))]));

        // The tap waits out one rebuild before it says anything, so the server has to stay lost.
        LoseTheServer(client);
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        await GiveUpRebuildingAsync(client);

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Messages.State.MessagesByTopic.ShouldNotContainKey("topic-1");
    }

    [Fact]
    public async Task TwoFailedUserActions_InTheSameWindow_ProduceOneToast()
    {
        await using var client = new ScriptedChatClient();
        await client.ConnectAsync();
        SeedTopic(client);

        client.GoNotLive();
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "hello"));
        await TestChat.Eventually(() => client.Toasts.State.Toasts.Count == 1);
        client.Dispatcher.Dispatch(new RemoveTopic("topic-1", "agent-1", 10, 20));

        await TestChat.Eventually(() => client.Topics.State.Topics.Any(topic => topic.TopicId == "topic-1"));
        client.Toasts.State.Toasts.Count.ShouldBe(1);
    }

    private static void SeedTopic(ScriptedChatClient client)
    {
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(TestChat.Topic("topic-1"))]));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
    }
}
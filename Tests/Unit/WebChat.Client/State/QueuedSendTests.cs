using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.State;

// A message sent while a reply streams is queued by the hub rather than drawn: it shows as a chip
// above the composer until its turn starts, when the hub writes it on the stream and the page draws it
// there, after the reply it followed.
public sealed class QueuedSendTests
{
    [Fact]
    public async Task ASendWhileAReplyStreams_IsQueued_DrawsNothing_AndLeavesTheReplyBubbleOpen()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await RunsAsync(client);
        transport.QueuesSends(behind: 1);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));

        await TestChat.Eventually(() => transport.Sends.Count == 2);
        await Eventually.Settle();
        Shown(client).ShouldBe(["user: first"]);
        client.Streaming.State.StreamingByTopic["topic-1"].Content.ShouldBe("thinking");
        reply.Release();
    }

    [Fact]
    public async Task AQueuedMessage_IsDrawnOnce_WhenTheHubWritesItOnTheStream_AfterTheReplyItFollowed()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await RunsAsync(client);
        transport.QueuesSends(behind: 1);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "ok"));
        await TestChat.Eventually(() => transport.Sends.Count == 2);
        var queuedAs = transport.Sends[1].SentAs;
        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;

        reply.Write(new ChatStreamMessage { Content = " done", MessageId = "m-1" });
        reply.Write(new ChatStreamMessage { IsComplete = true, MessageId = "m-1" });
        reply.Write(new ChatStreamMessage
        {
            Content = "ok", UserMessage = new UserMessageInfo("fran", DateTimeOffset.UtcNow, "Fran", queuedAs)
        });
        reply.Write(new ChatStreamMessage { Content = "Noted.", MessageId = "m-2" });
        reply.Release();
        await replyEnding;

        Shown(client).ShouldBe(["user: first", "assistant: thinking done", "user: ok", "assistant: Noted."]);
    }

    // One of two messages steered together refused by the agent after the hub drew them: its refusal comes
    // right under the steers, before their one answer, and the page draws it there, the answer after it, as
    // for a steer refused as it arrived.
    [Fact]
    public async Task TwoSteersDrawnTogether_TheSecondRefusedLate_AreDrawnWithTheRefusal_ThenTheAnswer()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await RunsAsync(client);
        transport.QueuesSends(behind: 1);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "the other one"));
        await TestChat.Eventually(() => transport.Sends.Count == 2);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "and in red"));
        await TestChat.Eventually(() => transport.Sends.Count == 3);
        var queuedAs = transport.Sends.Skip(1).Select(turn => turn.SentAs).ToList();
        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;

        reply.Write(new ChatStreamMessage { IsComplete = true, MessageId = "m-1" });
        reply.Write(new ChatStreamMessage
        {
            Content = "the other one", UserMessage = new UserMessageInfo("fran", DateTimeOffset.UtcNow, "Fran", queuedAs[0])
        });
        reply.Write(new ChatStreamMessage
        {
            Content = "and in red", UserMessage = new UserMessageInfo("fran", DateTimeOffset.UtcNow, "Fran", queuedAs[1])
        });
        reply.Write(new ChatStreamMessage { Error = "You were disabled.", IsComplete = true });
        reply.Write(new ChatStreamMessage { Content = "The other one.", MessageId = "m-2" });
        reply.Write(new ChatStreamMessage { IsComplete = true, MessageId = "m-2" });
        reply.Release();
        await replyEnding;

        Shown(client).ShouldBe([
            "user: first", "assistant: thinking", "user: the other one", "user: and in red",
            "assistant: You were disabled.", "assistant: The other one."
        ]);
        client.Messages.State.MessagesByTopic["topic-1"].Select(m => m.IsError)
            .ShouldBe([false, false, false, false, true, false]);
    }

    // The same words sent earlier and loaded with the history carry no send's id; a queued message is
    // known by its own, so it is drawn even when its words repeat one already on the page.
    [Fact]
    public async Task AQueuedMessageRepeatingWordsAlreadyOnThePage_IsStillDrawn()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client, [new ChatHistoryMessage("u0", "user", "ok", "fran", DateTimeOffset.UnixEpoch)]);
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await RunsAsync(client);
        transport.QueuesSends(behind: 1);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "ok"));
        await TestChat.Eventually(() => transport.Sends.Count == 2);
        var queuedAs = transport.Sends[1].SentAs;
        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;

        reply.Write(new ChatStreamMessage { IsComplete = true, MessageId = "m-1" });
        reply.Write(new ChatStreamMessage
        {
            Content = "ok", UserMessage = new UserMessageInfo("fran", DateTimeOffset.UtcNow, "Fran", queuedAs)
        });
        reply.Release();
        await replyEnding;

        Shown(client).Count(line => line == "user: ok").ShouldBe(2);
    }

    // The reply this page still reads was over at the hub: the turn started, and its message is drawn at the end.
    [Fact]
    public async Task ASendWhileAReplyStreams_ThatTheHubStarts_IsDrawnAsANewMessage_AndFollowedNext()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var older = new GatedChatStream();
        var newer = new GatedChatStream { Opening = new ChatStreamMessage { Content = "again", MessageId = "m-2" } };
        transport.StartsSends(older, newer);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await RunsAsync(client);

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));

        await TestChat.Eventually(() => Shown(client).Contains("user: second"));
        older.Release();
        await TestChat.Eventually(() => client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "again");
        Shown(client).ShouldBe(["user: first", "assistant: thinking", "user: second"]);
        newer.Release();
    }

    // Nothing was drawn for it, so its words go back to the composer rather than being lost.
    [Fact]
    public async Task ASendWhileAReplyStreams_ThatTheHubRefuses_IsToldAsTheRefusal_AndItsWordsGoBackToTheComposer()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await RunsAsync(client);
        transport.Answer("SendTurn", (Func<object?[], object?>)(_ =>
            throw new HubException("An unexpected error occurred invoking 'SendTurn' on the server. HubException: This device was signed out")));

        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));

        await TestChat.Eventually(() => client.Toasts.State.Toasts.Any(t => t.Message.Contains("signed out")));
        Shown(client).ShouldBe(["user: first"]);
        client.Composer.State.Handed.ShouldNotBeNull().Text.ShouldBe("second");
        reply.Release();
    }

    // A stop as the queued message's turn was about to start hands it back: the page shows its words in
    // the composer, ready to send again, and never as a message that was sent.
    [Fact]
    public async Task AQueuedMessageAStopHandsBack_IsInTheComposer_AndNeverDrawnAsSent()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        var reply = new GatedChatStream();
        transport.StartsSends(reply);
        transport.Answer("CancelTopic", (object?)null);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "first"));
        await RunsAsync(client);
        transport.QueuesSends(behind: 1);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));
        await TestChat.Eventually(() => transport.Sends.Count == 2);
        var replyEnding = client.Service<TopicStreams>().Snapshot("topic-1").Completion!;
        transport.Answer("TakeReturned", (IReadOnlyList<ReturnedMessage>)[new ReturnedMessage("q1", "second", [], null)]);

        client.Dispatcher.Dispatch(new CancelStreaming("topic-1"));
        reply.Release();
        await replyEnding;
        transport.Raise("OnQueueReturned", new QueueReturnedNotification("topic-1", "default"));

        await TestChat.Eventually(() => client.Composer.State.Handed is not null);
        ComposerSelectors.Place("", client.Composer.State.Handed!)
            .ShouldBe("second");
        await Eventually.Settle();
        Shown(client).ShouldNotContain("user: second");
        transport.Sends.Count.ShouldBe(2);
    }

    // A send the page drew as sent that the hub then hands back, a stop having landed as its turn
    // started: the hub tells the sender's every page which sends those were, so the page that drew it
    // takes it off again, whichever of the person's pages takes the words into its composer.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASendTheHubHandsBack_IsTakenOffThePageThatDrewIt(bool takenHere)
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client);
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        var reply = new GatedChatStream { Opening = null };
        transport.StartsSends(reply);
        client.Dispatcher.Dispatch(new SendMessage("topic-1", "second"));
        await TestChat.Eventually(() => transport.Sends.Count == 1);
        var sentAs = transport.Sends[0].SentAs;
        Shown(client).ShouldBe(["user: second"]);
        transport.Answer("TakeReturned", (IReadOnlyList<ReturnedMessage>)(takenHere
            ? [new ReturnedMessage("q1", "second", [], null, sentAs)]
            : []));

        reply.Release();
        transport.Raise("OnQueueReturned", new QueueReturnedNotification("topic-1", "default", [sentAs]));

        await TestChat.Eventually(() => !Shown(client).Contains("user: second"));
        if (takenHere)
        {
            await TestChat.Eventually(() => client.Composer.State.Handed is not null);
            ComposerSelectors.Place("", client.Composer.State.Handed!).ShouldBe("second");
        }
    }

    // Retry on a refusal that is not the last bubble sends the refused message again as a new one, at the
    // end, where a message sent now goes: what followed it stays as it was, and so does the refused
    // message, as the conversation keeps it (a failed turn stays where it was when another follows it).
    [Fact]
    public async Task RetryingARefusalThatIsNotTheLastBubble_SendsItsMessageAgain_AtTheEnd()
    {
        await using var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        SeedTopic(client,
        [
            new ChatHistoryMessage("u1", "user", "second", "fran", DateTimeOffset.UnixEpoch, Attachments: [_photo]),
            new ChatHistoryMessage(null, "assistant", "This device was signed out", null, DateTimeOffset.UnixEpoch, IsError: true),
            new ChatHistoryMessage("u2", "user", "first", "marta", DateTimeOffset.UnixEpoch),
            new ChatHistoryMessage("a2", "assistant", "done", null, DateTimeOffset.UnixEpoch)
        ]);
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        var refused = client.Messages.State.MessagesByTopic["topic-1"][0];

        client.Dispatcher.Dispatch(new RetryRefused("topic-1", refused));

        await TestChat.Eventually(() => transport.Sends.Count == 1);
        transport.Sends[0].Message.ShouldBe("second");
        transport.Sends[0].Attachments.ShouldBe([_photo]);
        Shown(client).ShouldBe([
            "user: second", "assistant: This device was signed out", "user: first", "assistant: done", "user: second"
        ]);
    }

    private static Task RunsAsync(ScriptedChatClient client) => TestChat.Eventually(() =>
        client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == "thinking");

    private static readonly AttachmentReference _photo = new()
    {
        Id = "7-42/abc",
        FileName = "photo.png",
        MediaType = "image/png",
        SizeBytes = 4
    };

    private static IReadOnlyList<string> Shown(ScriptedChatClient client) =>
    [
        .. client.Messages.State.MessagesByTopic.GetValueOrDefault("topic-1", [])
            .Select(message => $"{message.Role}: {message.Content}")
    ];

    private static void SeedTopic(ScriptedChatClient client, IReadOnlyList<ChatHistoryMessage>? history = null)
    {
        client.Dispatcher.Dispatch(new SetAgents([new AgentCatalogEntry("agent-1", "Agent One", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded([StoredTopic.FromMetadata(TestChat.Topic("topic-1"))]));
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1",
            [.. (history ?? []).Select(h => h.ToChatMessageModel())]));
    }
}
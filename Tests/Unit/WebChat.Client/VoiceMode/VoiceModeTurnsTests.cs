using Domain.DTOs;
using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Effects;
using WebChat.Client.State.VoiceMode;
using static Tests.Unit.WebChat.Client.VoiceMode.SpokenChat;

namespace Tests.Unit.WebChat.Client.VoiceMode;

// The reply being said among the other turns on its stream: the next in the queue follows it, and a service's (a
// schedule's, a watch's) runs beside it. The order each comes in is the hub's (ChatHubQueueTests.TurnEnds.cs).
public sealed class VoiceModeTurnsTests
{
    private const string First = "Mañana lloverá por la tarde. ";
    private const string Rest = "Lleva paraguas y sal temprano de casa.";
    private const string Others = "Una tortilla de patatas con ensalada estaría bien.";

    [Fact]
    public async Task AServicesTurnBesideTheReply_IsNotSaid_AndItsEndDoesNotCutTheReplyShort()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First));
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);

        reply.Write(Sent("riega las plantas", "scheduler", sentAs: null));
        reply.Write(Text("fire-1", Others) with { AgentInitiated = true });
        reply.Write(_end with { AgentInitiated = true });
        await TestChat.Eventually(() => Shown(client, Others));
        client.Voice.Calls.ShouldNotContain("finish");
        reply.Write(Text("m1", Rest));
        reply.Write(_end);

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe([First.Trim(), Rest]);
        reply.Release();
    }

    // The stream goes on past the reply: words said now would wait behind whoever is answered there.
    [Theory]
    [InlineData("another member's message")]
    [InlineData("a service's turn begun after it")]
    [InlineData("a service's turn begun beside it")]
    public async Task TheReply_IsSaidToItsEndAndNoFurther_WhateverFollowsIt(string follows)
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First + Rest));
        var isService = follows != "another member's message";
        var next = Sent("¿qué cenamos?", isService ? "scheduler" : "ana", isService ? null : "c-ana");
        ChatStreamMessage[] order = follows == "a service's turn begun beside it" ? [next, _end] : [_end, next];
        order.ToList().ForEach(reply.Write);
        reply.Write(Text("m2", Others) with { AgentInitiated = isService });

        await TestChat.Eventually(() => Shown(client, Others));
        client.Voice.Calls.Count(call => call == "finish").ShouldBe(1);
        client.Voice.Said.ShouldBe([First.Trim(), Rest]);

        client.Service<VoiceModeEffect>().Said();
        await TestChat.Eventually(() => client.Voice.Calls.Contains("close done"));
        client.Voice.Listens.ShouldBe(1);
        reply.Release();
    }

    // The queue's next is vouched for before it is written, and a short reply has left the speaker by then.
    [Fact]
    public async Task AnotherMembersMessage_WrittenOnceTheReplyWasSaid_EndsTheConversation()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First));
        reply.Write(_end);
        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Service<VoiceModeEffect>().Said();
        Phase(client).ShouldBe(VoiceModePhase.Thinking);

        reply.Write(Sent("¿qué cenamos?", "ana", "c-ana"));

        await TestChat.Eventually(() => client.Voice.Calls.Contains("close done"));
        client.Voice.Listens.ShouldBe(1);
        reply.Release();
    }

    // The turn's end and the stream's are two words of the hub's, and the speaker can be done between them.
    [Fact]
    public async Task AReplySaidBeforeItsStreamEnds_IsFollowedUpOnceItDoes()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First));
        reply.Write(_end);
        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Service<VoiceModeEffect>().Said();
        await Eventually.Settle();
        client.Voice.Listens.ShouldBe(1);

        reply.Release();

        await TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(Options.PlaybackTailMs));
        await TestChat.Eventually(() => client.Voice.Listens == 2);
    }

    // Typed while the reply was written, and queued behind it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReplyToOnesOwnTypedMessage_IsSaidToo(bool afterTheReplyWasSaid)
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First));
        reply.Write(_end);
        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        if (afterTheReplyWasSaid)
        {
            client.Service<VoiceModeEffect>().Said();
        }

        reply.Write(Sent("¿y el jueves?", "fran", "c-typed"));
        reply.Write(Text("m2", "El jueves saldrá el sol todo el día."));
        reply.Write(_end);
        await TestChat.Eventually(() => client.Voice.Calls.Count(call => call == "finish") == 2);
        client.Voice.Said.ShouldBe([First.Trim(), "El jueves saldrá el sol todo el día."]);

        reply.Release();
        await TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));
        client.Service<VoiceModeEffect>().Said();
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(Options.PlaybackTailMs));
        await TestChat.Eventually(() => client.Voice.Listens == 2);
    }

    // Steered in, two go in together where the running turn ends, and one reply answers both.
    [Fact]
    public async Task OnesOwnMessagesAnsweredTogether_HaveOneReplySaid()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First));
        reply.Write(_end);
        reply.Write(Sent("¿y el jueves?", "fran", "c-1"));
        reply.Write(Sent("¿y el viernes?", "fran", "c-2"));
        reply.Write(Text("m2", $"{Others} {Rest} "));
        await TestChat.Eventually(() => client.Voice.Said.Count == 2);
        client.Voice.Calls.Count(call => call == "finish").ShouldBe(1);

        reply.Write(_end);

        await TestChat.Eventually(() => client.Voice.Calls.Count(call => call == "finish") == 2);
        client.Voice.Said.ShouldBe([First.Trim(), $"{Others} {Rest}"]);
        reply.Release();
    }

    // The end is in the state the page comes back to, and nowhere on the wire it then opens.
    [Fact]
    public async Task AReplyThatEndedWhileItsWireWasLost_IsSaidToItsEndAndNoFurther_WhenItsStreamGoesOn()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First + "Lleva"));
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        await LoseWireAsync(client, reply);

        var resumed = await BackAsync(client, history: [], carried:
        [
            HubSends.MessageOf(client.Transport.Sends.Single()), Text("m1", First + Rest), _end,
            Sent("¿qué cenamos?", "ana", "c-ana"), Text("m2", Others)
        ]);

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe([First.Trim(), Rest]);
        resumed.Release();
    }

    [Fact]
    public async Task TheReplyToOnesOwnTypedMessage_IsSaidToo_WhenItBeganWhileTheWireWasLost()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First + "Lleva"));
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        await LoseWireAsync(client, reply);

        var resumed = await BackAsync(client, history: [], carried:
        [
            HubSends.MessageOf(client.Transport.Sends.Single()), Text("m1", First + Rest), _end,
            Sent("¿y el jueves?", "fran", "c-typed"), Text("m2", "El jueves saldrá")
        ]);
        resumed.Write(Text("m2", " el sol todo el día."));
        resumed.Write(_end);

        await TestChat.Eventually(() => client.Voice.Said.Count == 3);
        client.Voice.Said.ShouldBe([First.Trim(), Rest, "El jueves saldrá el sol todo el día."]);
        resumed.Release();
    }

    // The state the page comes back to begins with the turns it has heard already, and only the one it waits on goes
    // on: the sentence being written is not over for them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReplyToOnesOwnTypedMessage_IsSaidInOnePiece_WhenItsWireIsLost(bool overMeanwhile)
    {
        await using var client = await StartAsync();
        var reply = await AnsweringTheTypedMessageAsync(client);
        reply.Write(Text("m2", "El jueves sal"));
        await TestChat.Eventually(() => Shown(client, "El jueves sal"));
        await LoseWireAsync(client, reply);

        ChatStreamMessage[] rest = [Text("m2", overMeanwhile ? "El jueves saldrá el sol todo el día." : "El jueves sal")];
        var resumed = await BackAsync(client, history: [], carried:
        [
            HubSends.MessageOf(client.Transport.Sends.Single()), Text("m1", First), _end, _typed,
            .. overMeanwhile ? [.. rest, _end] : rest
        ]);
        if (!overMeanwhile)
        {
            resumed.Write(Text("m2", "drá el sol todo el día."));
            resumed.Write(_end);
        }

        await TestChat.Eventually(() => client.Voice.Calls.Count(call => call == "finish") == 2);
        client.Voice.Said.ShouldBe([First.Trim(), "El jueves saldrá el sol todo el día."]);
        resumed.Release();
    }

    [Fact]
    public async Task AnApprovalAskedAloud_IsStillAnswered_WhenItsWireIsLost()
    {
        await using var client = await StartAsync();
        var reply = await AnsweringTheTypedMessageAsync(client);
        reply.Write(Approval("fran"));
        await TestChat.Eventually(() => client.Voice.Calls.Count(call => call == "finish") == 2);
        client.Transport.Answer("GetPendingApprovalsForTopic", (IReadOnlyList<ToolApprovalRequestMessage>)[Approval("fran").ApprovalRequest!]);
        await LoseWireAsync(client, reply);

        var resumed = await BackAsync(client, history: [], carried:
            [HubSends.MessageOf(client.Transport.Sends.Single()), Text("m1", First), _end, _typed]);
        client.Service<VoiceModeEffect>().Said();
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(Options.PlaybackTailMs));

        await TestChat.Eventually(() => client.Voice.Listens == 2);
        client.Voice.Said.ShouldBe([First.Trim(), "¿Apruebas turn_off? Di sí o no."]);
        resumed.Release();
    }

    // Answered on another of its asker's devices, or over, as the page was away: nobody is asking any more.
    [Fact]
    public async Task AnApprovalSettledWhileTheWireWasLost_IsNoLongerAskedAloud()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "apaga la luz");
        reply.Write(Approval("fran"));
        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Service<VoiceModeEffect>().Said();
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(Options.PlaybackTailMs));
        await TestChat.Eventually(() => client.Voice.Listens == 2);
        client.Transport.Answer("GetPendingApprovalsForTopic", (IReadOnlyList<ToolApprovalRequestMessage>)[]);
        await LoseWireAsync(client, reply);

        var resumed = await BackAsync(client, history: [], carried: [HubSends.MessageOf(client.Transport.Sends.Single())]);

        await TestChat.Eventually(() => client.Voice.Calls.Contains("stop-listening"));
        Phase(client).ShouldBe(VoiceModePhase.Thinking);
        resumed.Release();
    }

    // A service's turn over long since is no news either: the conversation goes on once the stream ends.
    [Fact]
    public async Task AReplySaidBeforeItsStreamEnds_IsFollowedUp_WhenTheWireIsLostBetween()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        ChatStreamMessage[] written =
        [
            Sent("riega las plantas", "scheduler", sentAs: null), Text("fire-1", Others) with { AgentInitiated = true },
            _end with { AgentInitiated = true }, Text("m1", First), _end
        ];
        written.ToList().ForEach(reply.Write);
        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Service<VoiceModeEffect>().Said();
        await LoseWireAsync(client, reply);

        var resumed = await BackAsync(
            client, history: [], carried: [HubSends.MessageOf(client.Transport.Sends.Single()), .. written]);
        Phase(client).ShouldBe(VoiceModePhase.Thinking);
        resumed.Release();

        await TestChat.Eventually(() => !client.Streaming.State.StreamingTopics.Contains("topic-1"));
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(Options.PlaybackTailMs));
        await TestChat.Eventually(() => client.Voice.Listens == 2);
        client.Voice.Said.ShouldBe([First.Trim()]);
    }

    // Said, and typed again as it was not answered yet: two messages, each with a reply of its own.
    [Fact]
    public async Task TheSameWordsSentTwice_HaveBothRepliesSaid_WhenTheFirstEndedWhileItsWireWasLost()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(HubSends.MessageOf(client.Transport.Sends.Single()));
        reply.Write(Text("m1", First + "Lleva"));
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        await LoseWireAsync(client, reply);

        var resumed = await BackAsync(client,
            history:
            [
                new ChatHistoryMessage(null, "user", "qué tiempo hará", null, null, EntryId: "e1")
                    { SentAs = client.Transport.Sends.Single().SentAs },
                new ChatHistoryMessage("m1", "assistant", First + Rest, null, null, EntryId: "e2")
            ],
            carried: [Sent("qué tiempo hará", "fran", "c-typed"), Text("m2", Others)]);
        resumed.Write(_end);

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe([First.Trim(), Rest, Others]);
        resumed.Release();
    }

    // Its own stream ended meanwhile, and the topic is on another turn's: the end is told nowhere, and the rest of
    // the reply is found by the words it answers, in the conversation read again.
    [Theory]
    [InlineData("ana", false)]
    [InlineData("fran", true)]
    public async Task AReplyThatEndedWhileItsWireWasLost_IsSaidToItsEnd_WhenAnotherTurnsStreamRuns(
        string asker, bool isTheirConversation)
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First + "Lleva"));
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        await LoseWireAsync(client, reply);

        var resumed = await BackAsync(client,
            history:
            [
                new ChatHistoryMessage(null, "user", "qué tiempo hará", null, null, EntryId: "e1"),
                new ChatHistoryMessage("m1", "assistant", First + Rest, null, null, EntryId: "e2")
            ],
            carried: [Sent("¿qué cenamos?", asker, "c-next"), Text("m2", Others)]);
        resumed.Write(_end);

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe([First.Trim(), Rest, .. isTheirConversation ? [Others] : Array.Empty<string>()]);
        resumed.Release();
    }

    // What a service's turn says, or that it failed, is no answer to what was asked.
    [Theory]
    [InlineData("its words")]
    [InlineData("its failure")]
    public async Task AServicesTurnBesideAReplyNotYetBegun_LeavesItWaitedFor(string says)
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Sent("riega las plantas", "scheduler", sentAs: null));
        reply.Write(says == "its words"
            ? Text("fire-1", Others) with { AgentInitiated = true }
            : new ChatStreamMessage { Error = "The model refused.", IsComplete = true, AgentInitiated = true });
        reply.Write(_end with { AgentInitiated = true });
        await TestChat.Eventually(() => says == "its words" ? Shown(client, Others) : client.Toasts.State.Toasts.Any());
        Phase(client).ShouldBe(VoiceModePhase.Thinking);

        if (says == "its words")
        {
            await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(Options.ReplyTimeoutMs));
            await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
            client.Voice.Said.ShouldBeEmpty();
        }
        else
        {
            reply.Write(Text("m1", First));
            await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        }

        reply.Release();
    }

    // Offered to them on their own page and channels, and the hub takes no answer to it from anybody else.
    [Fact]
    public async Task AnApprovalAskedOfSomebodyElse_IsNotAskedAloud()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Approval("ana"));
        reply.Write(Text("m1", First));

        await TestChat.Eventually(() => client.Voice.Said.Count > 0);
        client.Voice.Said.ShouldBe([First.Trim()]);
        client.Service<ApprovalStore>().State.Pending.ShouldHaveSingleItem();
        reply.Release();
    }

    private static readonly ChatStreamMessage _end = new() { IsComplete = true, MessageId = "topic-1" };

    private static readonly ChatStreamMessage _typed = Sent("¿y el jueves?", "fran", "c-typed");

    // The reply to what was said is over, and the one to what was typed meanwhile follows on the same stream.
    private static async Task<GatedChatStream> AnsweringTheTypedMessageAsync(ScriptedChatClient client)
    {
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(Text("m1", First));
        reply.Write(_end);
        reply.Write(_typed);
        await TestChat.Eventually(() => client.Streaming.State.TurnsOn("topic-1").Persons
                                        && client.Voice.Calls.Contains("finish"));
        return reply;
    }

    private static ChatStreamMessage Approval(string askedBy) => new()
    {
        ApprovalRequest = new ToolApprovalRequestMessage(
            "approval-1", [new ToolApprovalRequest(null, "mcp__home__turn_off", new Dictionary<string, object?>())], askedBy)
    };

    private static ChatStreamMessage Text(string id, string words) => new() { MessageId = id, Content = words };

    private static ChatStreamMessage Sent(string words, string sender, string? sentAs) => new()
    {
        Content = words, UserMessage = new UserMessageInfo(sender, DateTimeOffset.UtcNow, null, sentAs)
    };

    private static bool Shown(ScriptedChatClient client, string words) =>
        client.Messages.State.For("topic-1").Messages.Any(message => message.Content == words)
        || client.Streaming.State.StreamingByTopic.GetValueOrDefault("topic-1")?.Content == words;

    // The page back on its connection, the topic's stream as far as `carried`.
    private static async Task<GatedChatStream> BackAsync(
        ScriptedChatClient client, IReadOnlyList<ChatHistoryMessage> history, IReadOnlyList<ChatStreamMessage> carried)
    {
        var resumed = new GatedChatStream { Opening = null };
        client.Transport.Runs("topic-1", resumed, 7, [.. carried.Select((chunk, at) => chunk with { SequenceNumber = at + 1 })]);
        client.Transport.Answer("GetHistoryOutline", history);
        await client.Transport.RaiseReconnectingAsync(null);
        await client.Transport.RaiseReconnectedAsync("connection-2");
        await TestChat.Eventually(() => client.Transport.Calls.Count(call => call.MethodName == "ResumeStreamFrom") == 2);
        return resumed;
    }
}
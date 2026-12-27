using Domain.DTOs.WebChat;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Topics;
using WebChat.Client.State.VoiceMode;
using static Tests.Unit.WebChat.Client.VoiceMode.SpokenChat;

namespace Tests.Unit.WebChat.Client.VoiceMode;

// What gets in the way of a spoken conversation and does not end it: whatever part of the reply was not
// said yet still is, and none of it twice.
public sealed class VoiceModeInterruptionTests
{
    private const string First = "Mañana lloverá por la tarde. ";
    private const string Rest = "Lleva paraguas y sal temprano de casa.";

    // Somebody else's message closes the bubble off, and the rest of the reply is written on the page's own
    // copy of it, never on the live buffer again.
    [Fact]
    public async Task AReplyAnotherMessageCameInBeside_IsSaidToItsEnd()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = First });
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);

        reply.Write(new ChatStreamMessage
        {
            Content = "¿y yo?", UserMessage = new UserMessageInfo("someone-else", DateTimeOffset.UnixEpoch)
        });
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = Rest });
        reply.Release();

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe([First.Trim(), Rest]);
    }

    // The same where the bubble was closed with nothing said of it yet: the page showed the words and the
    // person heard the turn end without them.
    [Fact]
    public async Task ALongMessageWrittenOnThePage_IsSaidAsItIsWritten()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = "Mañana" });
        reply.Write(new ChatStreamMessage
        {
            Content = "¿y yo?", UserMessage = new UserMessageInfo("someone-else", DateTimeOffset.UnixEpoch)
        });

        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = " lloverá por la tarde. " });

        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        client.Voice.Said.ShouldBe([First.Trim()]);
        client.Voice.Calls.ShouldNotContain("finish");
        reply.Release();
    }

    [Fact]
    public async Task AReplyWhoseWireWasLost_IsSaidOn_OnceItIsTakenUpAgain()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = First + "Lleva" });
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        await LoseWireAsync(client, reply);
        var resumed = new GatedChatStream { Opening = null };
        client.Transport.Answer("GetStreamState", new StreamState(
            true,
            [
                Said("qué tiempo hará"),
                new ChatStreamMessage { MessageId = "m1", Content = First + Rest, SequenceNumber = 1 },
                new ChatStreamMessage { MessageId = "m2", Content = " El jueves saldrá", SequenceNumber = 2 }
            ],
            "m2", "qué tiempo hará", null));
        client.Transport.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)[]);
        client.Transport.Answer("ResumeStreamFrom", _ => resumed.Chunks());

        await client.Transport.RaiseReconnectingAsync(null);
        await client.Transport.RaiseReconnectedAsync("connection-2");
        await TestChat.Eventually(() => client.Transport.Calls.Any(call => call.MethodName == "ResumeStreamFrom"));
        resumed.Write(new ChatStreamMessage { MessageId = "m2", Content = " el sol." });
        resumed.Release();

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe([First.Trim(), Rest, "El jueves saldrá el sol."]);
    }

    // Over before the page was back: the conversation read again is all there is of its end.
    [Fact]
    public async Task AReplyThatEndedWhileItsWireWasLost_IsSaidToItsEnd()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "qué tiempo hará");
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = First + "Lleva" });
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        client.Transport.RunsNothing();
        client.Transport.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)
        [
            new ChatHistoryMessage("m0", "assistant", "Lo de ayer.", null, null, EntryId: "e0"),
            new ChatHistoryMessage(null, "user", "qué tiempo hará", null, null, EntryId: "e1"),
            new ChatHistoryMessage("m1", "assistant", First + Rest, null, null, EntryId: "e2"),
            new ChatHistoryMessage("m2", "assistant", "El jueves saldrá el sol.", null, null, EntryId: "e3"),
            new ChatHistoryMessage(null, "user", "¿y yo?", null, null, EntryId: "e4"),
            new ChatHistoryMessage("m3", "assistant", "Tú también.", null, null, EntryId: "e5")
        ]);
        await LoseWireAsync(client, reply);

        await client.Transport.RaiseReconnectingAsync(null);
        await client.Transport.RaiseReconnectedAsync("connection-2");

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe([First.Trim(), Rest, "El jueves saldrá el sol."]);
    }

    // The conversation read again before its last turn was kept: the same words said earlier in it, and what
    // answered them then, are no answer to these.
    [Fact]
    public async Task AReplyNotYetKeptOnceThePageIsBack_IsNotTheAnswerToTheSameWordsBefore()
    {
        await using var client = await StartAsync();
        ChatHistoryMessage[] before =
        [
            new(null, "user", "sí", null, null, EntryId: "e1"),
            new("m0", "assistant", "Apagada la luz del salón.", null, null, EntryId: "e2")
        ];
        client.Dispatcher.Dispatch(MessagesLoaded.Of("topic-1", before));
        var reply = await AskedAsync(client, "sí");
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = First });
        await TestChat.Eventually(() => client.Voice.Said.Count == 1);
        client.Transport.RunsNothing();
        client.Transport.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)before);
        await LoseWireAsync(client, reply);

        await client.Transport.RaiseReconnectingAsync(null);
        await client.Transport.RaiseReconnectedAsync("connection-2");

        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.Voice.Said.ShouldBe([First.Trim()]);
    }

    // A connection renewed as the button was pressed is back in a moment.
    [Fact]
    public async Task VoiceModeTurnedOn_WhileTheConnectionComesBack_StartsOnceItIsBack()
    {
        await using var client = await StartAsync();
        client.GoNotLive();
        client.Dispatcher.Dispatch(new ConnectionReconnecting());

        client.Dispatcher.Dispatch(new ToggleVoiceMode());
        await client.Clock.WaitUntilArmedAsync(AskAcrossRenewal.LiveAgainWithin);
        client.GoLive();
        client.Dispatcher.Dispatch(new ConnectionReconnected());

        await TestChat.Eventually(() => client.Voice.Listens == 1);
        client.Toasts.State.Toasts.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFollowUp_WhileTheConnectionComesBack_IsHeardOnceItIsBack()
    {
        await using var client = await StartAsync();
        var reply = await AskedAsync(client, "hola");
        reply.Write(new ChatStreamMessage { MessageId = "m1", Content = "Hola." });
        reply.Release();
        await TestChat.Eventually(() => client.Voice.Calls.Contains("finish"));
        client.GoNotLive();
        client.Dispatcher.Dispatch(new ConnectionReconnecting());

        client.Service<VoiceModeEffect>().Said();
        await client.Clock.AdvancePastAsync(TimeSpan.FromMilliseconds(Options.PlaybackTailMs));
        await client.Clock.WaitUntilArmedAsync(AskAcrossRenewal.LiveAgainWithin);
        client.GoLive();
        client.Dispatcher.Dispatch(new ConnectionReconnected());

        await TestChat.Eventually(() => client.Voice.Listens == 2);
        Phase(client).ShouldBe(VoiceModePhase.Listening);
    }

    // One that does not come back says so once, as it always did.
    [Fact]
    public async Task VoiceModeTurnedOn_WhileTheConnectionNeverComesBack_SaysSo()
    {
        await using var client = await StartAsync();
        client.GoNotLive();
        client.Dispatcher.Dispatch(new ConnectionReconnecting());

        client.Dispatcher.Dispatch(new ToggleVoiceMode());
        await client.Clock.AdvancePastAsync(AskAcrossRenewal.LiveAgainWithin);

        await TestChat.Eventually(() => Phase(client) == VoiceModePhase.Off);
        client.Toasts.State.Toasts.ShouldHaveSingleItem();
    }

    private static ChatStreamMessage Said(string words) =>
        new() { Content = words, UserMessage = new UserMessageInfo(null, null), SequenceNumber = 0 };
}
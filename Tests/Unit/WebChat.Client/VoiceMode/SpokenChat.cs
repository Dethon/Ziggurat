using System.Net.WebSockets;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.VoiceMode;

namespace Tests.Unit.WebChat.Client.VoiceMode;

// A conversation open on a client whose browser can listen and speak, for whatever talks in it.
internal static class SpokenChat
{
    public static VoiceModeOptions Options { get; } = new(
        MaxTurns: 2, PlaybackTailMs: 400, FirstSegmentMinChars: 20, SegmentMinChars: 60, ReplyTimeoutMs: 120_000);

    public static async Task<ScriptedChatClient> StartAsync()
    {
        var client = new ScriptedChatClient();
        var transport = await client.ConnectAsync();
        transport.Answer("GetVoiceModeOptions", Options);
        client.Dispatcher.Dispatch(new SignedIn(new SignedInPerson("fran", "Fran", null, "home", ["member"])));
        client.Dispatcher.Dispatch(new SetAgents(
            [new AgentCatalogEntry("agent-1", "Agent One", null), new AgentCatalogEntry("agent-2", "Agent Two", null)]));
        client.Dispatcher.Dispatch(new SelectAgent("agent-1"));
        client.Dispatcher.Dispatch(new TopicsLoaded(
            [StoredTopic.FromMetadata(TestChat.Topic("topic-1")), StoredTopic.FromMetadata(TestChat.Topic("topic-2", 11, 21))]));
        client.Dispatcher.Dispatch(new SelectTopic("topic-1"));
        client.Dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        return client;
    }

    public static async Task ListeningAsync(ScriptedChatClient client)
    {
        client.Dispatcher.Dispatch(new ToggleVoiceMode());
        await TestChat.Eventually(() => client.Voice.Listens == 1);
    }

    // Something said, and its reply on the wire the test writes.
    public static async Task<GatedChatStream> AskedAsync(ScriptedChatClient client, string words)
    {
        var reply = new GatedChatStream { Opening = null };
        client.Transport.StartsSends(reply);
        await ListeningAsync(client);
        client.Service<VoiceModeEffect>().Heard(words);
        await TestChat.Eventually(() => client.Transport.Sends.Any(turn => turn.Spoken));
        return reply;
    }

    // Until the page knows: a browser hears of a dead socket before it opens the next, and a connection back before
    // the reply's reader has gone finds nothing to take up.
    public static async Task LoseWireAsync(ScriptedChatClient client, GatedChatStream reply)
    {
        reply.Fault(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
        await TestChat.Eventually(() => client.Service<TopicStreams>().Snapshot("topic-1").AwaitsItsWire);
    }

    public static VoiceModePhase Phase(ScriptedChatClient client) => client.Service<VoiceModeStore>().State.Phase;
}
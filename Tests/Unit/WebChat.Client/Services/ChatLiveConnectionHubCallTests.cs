using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Services;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Hub;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;

namespace Tests.Unit.WebChat.Client.Services;

// A hub call comes back with the server's answer or with not live. The states that answer not
// live are the point: the old guards checked only for a missing connection, and a connection
// that is connecting or reconnecting is present and still cannot carry a call.
public sealed class ChatLiveConnectionHubCallTests : IDisposable
{
    private readonly FakeTimeProvider _timeProvider = new();
    private readonly FakeHubConnectionFactory _factory = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly ConnectionStore _connectionStore;
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly StreamingStore _streamingStore;
    private readonly ChatLiveConnection _liveConnection;

    public ChatLiveConnectionHubCallTests()
    {
        _connectionStore = new ConnectionStore(_dispatcher);
        _topicsStore = new TopicsStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);

        var topicStreams = new TopicStreams(_dispatcher, _messagesStore);
        var pipeline = new MessagePipeline(
            _dispatcher, _messagesStore, topicStreams, NullLogger<MessagePipeline>.Instance);
        var hubEventDispatcher = new HubEventDispatcher(
            _dispatcher, _topicsStore, topicStreams, pipeline, new UserIdentityStore(_dispatcher));

        _liveConnection = new ChatLiveConnection(
            _factory,
            new HubEventBinder(hubEventDispatcher),
            new ConnectionEventDispatcher(_dispatcher),
            _timeProvider);
    }

    [Fact]
    public async Task InvokeAsync_Live_AnswersTheServersAnswer()
    {
        var connection = await ConnectAsync();
        connection.Answer("GetCount", 7);

        var result = await _liveConnection.InvokeAsync<int>("GetCount");

        result.IsLive.ShouldBeTrue();
        result.Value.ShouldBe(7);
    }

    [Fact]
    public async Task InvokeAsync_Live_PassesTheArgumentsThrough()
    {
        var connection = await ConnectAsync();
        connection.Answer("GetCount", 0);

        await _liveConnection.InvokeAsync<int>("GetCount", "agent-1", 42L);

        var call = connection.Calls.Single();
        call.MethodName.ShouldBe("GetCount");
        call.Arguments.ShouldBe(["agent-1", 42L]);
    }

    [Fact]
    public async Task EveryVerb_NoConnection_AnswersNotLive()
    {
        var invoke = await _liveConnection.InvokeAsync<int>("GetCount");
        var voidInvoke = await _liveConnection.InvokeAsync("SaveTopic", "topic-1", true);
        var stream = await _liveConnection.StreamAsync<int>("Count");

        (invoke.IsLive, voidInvoke.IsLive, stream.IsLive).ShouldBe((false, false, false));
    }

    [Theory]
    [InlineData(HubConnectionState.Connecting)]
    [InlineData(HubConnectionState.Reconnecting)]
    [InlineData(HubConnectionState.Disconnected)]
    public async Task EveryVerb_ConnectionNotUp_AnswersNotLiveBeforeAnyCall(HubConnectionState state)
    {
        var connection = await ConnectAsync();
        connection.Answer("GetCount", 7);
        connection.Answer("Count", Numbers(1, 2, 3));
        connection.State = state;

        var invoke = await _liveConnection.InvokeAsync<int>("GetCount");
        var voidInvoke = await _liveConnection.InvokeAsync("SaveTopic", "topic-1", true);
        var stream = await _liveConnection.StreamAsync<int>("Count");

        (invoke.IsLive, voidInvoke.IsLive, stream.IsLive).ShouldBe((false, false, false));
        connection.Calls.ShouldBeEmpty();
    }

    // The transport can die after the state check and before the answer arrives. That window
    // is a not-live window like any other, so the call answers not live instead of throwing.
    public static TheoryData<Exception> TransportFaults => new()
    {
        new InvalidOperationException(
            "The 'InvokeCoreAsync' method cannot be called if the connection is not active"),
        new TaskCanceledException("Invocation canceled: the connection closed mid-call"),
        new ObjectDisposedException(nameof(HubConnection)),
        new HttpRequestException("connection refused"),
        new TimeoutException("Server timeout elapsed without receiving a message"),
        new SocketException((int)SocketError.ConnectionReset),
        new WebSocketException(WebSocketError.ConnectionClosedPrematurely),
        new IOException("The transport aborted the connection")
    };

    // A client-side bug — a payload that cannot serialize, an argument the hub method rejects —
    // is not the transport answering. Calling it not live would toast connectivity advice over a
    // programming error and swallow the exception with no log; propagating it hands the fault to
    // the effect's fault logging instead.
    public static TheoryData<Exception> ProgrammingFaults => new()
    {
        new System.Text.Json.JsonException("cannot serialize the argument"),
        new ArgumentException("argument does not match the hub method"),
        // Not every InvalidOperationException is the connection dying — a caller can trip one
        // for reasons that have nothing to do with the transport (a hub handler misused, a
        // fake collaborator asserting its own state). Only the message SignalR itself throws
        // when a call races a dead connection is the transport speaking.
        new InvalidOperationException("The collection was modified after the enumerator was instantiated")
    };

    [Theory]
    [MemberData(nameof(ProgrammingFaults))]
    public async Task EveryVerb_AClientSideBugFaultsTheCall_PropagatesInsteadOfAnsweringNotLive(Exception fault)
    {
        var connection = await ConnectAsync();
        connection.Answer("GetCount", _ => throw fault);
        connection.Answer("SaveTopic", _ => throw fault);
        connection.Answer("Count", _ => throw fault);

        (await Should.ThrowAsync<Exception>(() => _liveConnection.InvokeAsync<int>("GetCount"))).ShouldBe(fault);
        (await Should.ThrowAsync<Exception>(() => _liveConnection.InvokeAsync("SaveTopic", "topic-1"))).ShouldBe(fault);
        (await Should.ThrowAsync<Exception>(() => _liveConnection.StreamAsync<int>("Count"))).ShouldBe(fault);
    }

    [Theory]
    [MemberData(nameof(TransportFaults))]
    public async Task EveryVerb_TransportDiesMidCall_AnswersNotLive(Exception fault)
    {
        var connection = await ConnectAsync();
        connection.Answer("GetCount", _ => throw fault);
        connection.Answer("SaveTopic", _ => throw fault);
        connection.Answer("Count", _ => throw fault);

        var invoke = await _liveConnection.InvokeAsync<int>("GetCount");
        var voidInvoke = await _liveConnection.InvokeAsync("SaveTopic", "topic-1", true);
        var stream = await _liveConnection.StreamAsync<int>("Count");

        (invoke.IsLive, voidInvoke.IsLive, stream.IsLive).ShouldBe((false, false, false));
    }

    // A hub stream is lazy: asking for it touches nothing, and the first pull is what reaches
    // the wire. So this is where a dead transport actually faults, and it has to answer not
    // live before the caller starts iterating rather than throwing into its consumer loop.
    [Theory]
    [MemberData(nameof(TransportFaults))]
    public async Task StreamAsync_TransportIsDeadOnTheFirstPull_AnswersNotLive(Exception fault)
    {
        var connection = await ConnectAsync();
        connection.Answer("Count", _ => FaultingStream(fault));

        var result = await _liveConnection.StreamAsync<int>("Count");

        result.IsLive.ShouldBeFalse();
    }

    // A HubException is the server answering: the call arrived and the handler faulted it.
    // Mapping that to not live would tell the user to retry a call the server already refused.
    [Fact]
    public async Task InvokeAsync_TheServerFaultsTheCall_PropagatesTheHubException()
    {
        var connection = await ConnectAsync();
        connection.Answer("GetCount", _ => throw new HubException("handler failed"));

        await Should.ThrowAsync<HubException>(() => _liveConnection.InvokeAsync<int>("GetCount"));
    }

    [Fact]
    public async Task VoidInvokeAsync_Live_ReachesTheTransport()
    {
        var connection = await ConnectAsync();

        var result = await _liveConnection.InvokeAsync("SaveTopic", "topic-1", true);

        result.IsLive.ShouldBeTrue();
        connection.Calls.Single().MethodName.ShouldBe("SaveTopic");
    }

    [Fact]
    public async Task StreamAsync_Live_AnswersTheServersStream()
    {
        var connection = await ConnectAsync();
        connection.Answer("Count", Numbers(1, 2, 3));

        var result = await _liveConnection.StreamAsync<int>("Count");

        result.IsLive.ShouldBeTrue();
        var seen = new List<int>();
        await foreach (var value in result.Value!)
        {
            seen.Add(value);
        }

        seen.ShouldBe([1, 2, 3]);
    }

    // The transport can as well die between two chunks — a phone's socket, while its page was in the
    // background. Nothing failed in the stream and it is not over: its reader is told the wire was lost,
    // by name, having read what came before. Raw, the fault was drawn as the reply's error.
    [Theory]
    [MemberData(nameof(TransportFaults))]
    public async Task StreamAsync_TransportDiesBetweenChunks_TellsTheReaderTheWireWasLost(Exception fault)
    {
        var connection = await ConnectAsync();
        connection.Answer("Count", _ => NumbersThenFault(fault, 1, 2));

        var result = await _liveConnection.StreamAsync<int>("Count");

        var seen = new List<int>();
        var lost = await Should.ThrowAsync<HubStreamLostException>(async () =>
        {
            await foreach (var value in result.Value!)
            {
                seen.Add(value);
            }
        });

        lost.InnerException.ShouldBe(fault);
        seen.ShouldBe([1, 2]);
    }

    // The server faulting the stream, or a bug in this client, is not the wire: the reader hears it.
    [Theory]
    [MemberData(nameof(ProgrammingFaults))]
    public async Task StreamAsync_AFaultBetweenChunksThatIsNotTheTransports_ReachesTheReader(Exception fault)
    {
        var connection = await ConnectAsync();
        connection.Answer("Count", _ => NumbersThenFault(fault, 1));

        var result = await _liveConnection.StreamAsync<int>("Count");

        (await Should.ThrowAsync<Exception>(async () =>
        {
            await foreach (var _ in result.Value!)
            {
            }
        })).ShouldBe(fault);
    }

    private static async IAsyncEnumerable<int> NumbersThenFault(Exception fault, params int[] values)
    {
        foreach (var value in values)
        {
            yield return value;
            await Task.Yield();
        }

        throw fault;
    }

    private async Task<FakeHubConnection> ConnectAsync()
    {
        await _liveConnection.ConnectAsync();
        return _factory.Created.Single();
    }

    private static async IAsyncEnumerable<int> FaultingStream(Exception fault)
    {
        await Task.Yield();
        throw fault;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<int> Numbers(params int[] values)
    {
        foreach (var value in values)
        {
            yield return value;
            await Task.Yield();
        }
    }

    public void Dispose()
    {
        _connectionStore.Dispose();
        _topicsStore.Dispose();
        _messagesStore.Dispose();
        _streamingStore.Dispose();
    }
}
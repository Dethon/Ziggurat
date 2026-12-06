using System.Net.WebSockets;
using global::Mcp.Hosting.Tunnel;
using Shouldly;

namespace Tests.Unit.Mcp.Hosting;

// The framework's own abort is not safe beside its reader: a connection dropped in the same moment has
// the reader clear what the abort is about to dispose, and the abort throws a NullReferenceException.
// Out of a tunnel's writer that ended the tunnel client's service, and with it a machine's stop.
public class TunnelSocketAbortTests
{
    [Fact]
    public void AnAbortTheFrameworkThrowsOutOf_IsStillAnAbort_AndThrowsNothing()
    {
        var socket = new SocketWhoseAbortRacesItsReader();

        Should.NotThrow(() => new TunnelSocket(socket).Abort());

        socket.Aborts.ShouldBe(1);
    }

    private sealed class SocketWhoseAbortRacesItsReader : WebSocket
    {
        public int Aborts { get; private set; }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            Aborts++;
            throw new NullReferenceException();
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override void Dispose()
        {
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromException<WebSocketReceiveResult>(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));

        public override Task SendAsync(
            ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
using System.Net.Sockets;

namespace Tests;

// A connection that fails the way HttpClient now and then reports a reset: a bare SocketException, never
// wrapped in an HttpRequestException. A catch for "the other side could not be reached" names both
// (dotnet-style.md, "HTTP calls").
public sealed class FailsBare : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        throw new SocketException((int)SocketError.ConnectionReset);
}
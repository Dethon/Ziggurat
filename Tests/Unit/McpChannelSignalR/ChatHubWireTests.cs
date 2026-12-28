using System.Net.WebSockets;
using System.Text;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

// What a reply costs on the way to a phone on a poor line. It goes out a few words at a time, each in a
// message that names every field a piece may have, so most of what was sent was the same names again.
public sealed class ChatHubWireTests
{
    // Asked of a real socket: the compression is agreed as it opens, between the browser and this server.
    [Fact]
    public async Task TheHubsSocket_IsCompressedForABrowserThatOffersIt()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddChatSignalR();
        await using var app = builder.Build();
        app.MapChatHub();
        await app.StartAsync();
        using var browser = new ClientWebSocket();
        browser.Options.DangerousDeflateOptions = new WebSocketDeflateOptions();
        browser.Options.CollectHttpResponseDetails = true;

        await browser.ConnectAsync(
            new Uri(app.Urls.Single().Replace("http:", "ws:", StringComparison.Ordinal) + "/hubs/chat"), CancellationToken.None);

        browser.HttpResponseHeaders.ShouldNotBeNull().ShouldContainKey("Sec-WebSocket-Extensions");
        browser.HttpResponseHeaders["Sec-WebSocket-Extensions"].Single().ShouldStartWith("permessage-deflate");
    }

    [Fact]
    public void APieceOfAReply_NamesOnlyWhatItCarries()
    {
        var protocol = new ServiceCollection().AddLogging().AddChatSignalR().BuildServiceProvider()
            .GetServices<IHubProtocol>().Single(p => p.Name == "json");

        var sent = Encoding.UTF8.GetString(protocol.GetMessageBytes(
            new StreamItemMessage("1", new ChatStreamMessage { Content = "Hello", MessageId = "m1", SequenceNumber = 7 })).Span);

        sent.ShouldContain("\"content\":\"Hello\"");
        sent.ShouldNotContain("null");
    }
}
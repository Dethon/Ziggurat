using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;

namespace McpChannelSignalR.Hubs;

public static class ChatHubEndpoint
{
    private const string Address = "/hubs/chat";

    // SignalR accepts its sockets itself and has no option for how, so they are asked for compressed on the
    // way in. The hub's alone: what comes over voice mode's beside it is sound, which this does little for.
    public static void MapChatHub(this WebApplication app)
    {
        app.UseWebSockets();
        app.Use((context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(Address)
                && context.Features.Get<IHttpWebSocketFeature>() is { } sockets)
            {
                context.Features.Set<IHttpWebSocketFeature>(new CompressedSockets(sockets));
            }

            return next(context);
        });
        app.MapHub<ChatHub>(Address);
    }

    // "Dangerous" is .NET's word for what compressing under encryption gives away: whoever can both get words
    // of their own into what a person is sent (a page the agent quotes) and watch its size on the line may
    // guess at what was beside them. The owner accepted that (2026-12-28) for a reply at a third of its size.
    private sealed class CompressedSockets(IHttpWebSocketFeature sockets) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => sockets.IsWebSocketRequest;

        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
        {
            context.DangerousEnableCompression = true;
            return sockets.AcceptAsync(context);
        }
    }
}
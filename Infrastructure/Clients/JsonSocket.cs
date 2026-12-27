using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Infrastructure.Clients;

// JSON over a websocket, a message a value.
internal static class JsonSocket
{
    private const int ReadSize = 32 * 1024;

    public static async Task SendJsonAsync(this WebSocket socket, JsonNode payload, CancellationToken ct) =>
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload), WebSocketMessageType.Text, true, ct);

    // Null once the other end closed. Read as bytes to its end: a long message comes in several reads, and a letter
    // of more than one byte may fall between two.
    public static async Task<JsonNode?> ReceiveJsonAsync(this WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[ReadSize];
        using var message = new MemoryStream();
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer, ct);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, received.Count);
            if (received.EndOfMessage)
            {
                return JsonNode.Parse(message.GetBuffer().AsSpan(0, (int)message.Length));
            }
        }
    }
}
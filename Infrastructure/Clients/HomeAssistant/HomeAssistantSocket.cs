using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Domain.Exceptions;

namespace Infrastructure.Clients.HomeAssistant;

// The commands Home Assistant answers over its websocket alone, one at a time. `home` is its http address.
internal sealed class HomeAssistantSocket(Uri? home, string token, TimeSpan timeout)
{
    // One connection per command, closed after it: a calendar edit happens at most once per user
    // request, so a pooled connection would only add reconnect and re-auth state to maintain. The
    // protocol: HA opens with auth_required, takes {type:auth, access_token}, answers auth_ok or
    // auth_invalid, then correlates each command by its id with one {type:result} frame.
    public async Task<JsonNode?> SendCommandAsync(JsonObject command, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var callCt = timeoutCts.Token;
        var uri = WebSocketUri();

        using var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(uri, callCt);

            var hello = await socket.ReceiveJsonAsync(callCt);
            if (hello?["type"]?.GetValue<string>() != "auth_required")
            {
                throw new HomeAssistantException("Home Assistant's websocket did not ask for authentication.");
            }

            await socket.SendJsonAsync(new JsonObject { ["type"] = "auth", ["access_token"] = token }, callCt);
            var auth = await socket.ReceiveJsonAsync(callCt);
            if (auth?["type"]?.GetValue<string>() != "auth_ok")
            {
                throw new HomeAssistantUnauthorizedException("Home Assistant rejected the access token (401).");
            }

            command["id"] = 1;
            await socket.SendJsonAsync(command, callCt);

            while (true)
            {
                var frame = await socket.ReceiveJsonAsync(callCt)
                            ?? throw new HomeAssistantException("Home Assistant closed the websocket before answering.");
                if (frame["id"]?.GetValue<int>() != 1 || frame["type"]?.GetValue<string>() != "result")
                {
                    continue;
                }
                if (frame["success"]?.GetValue<bool>() == true)
                {
                    return frame["result"];
                }
                throw CommandFailure(command, frame["error"]);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HomeAssistantException(
                $"Home Assistant did not answer the websocket command within {timeout.TotalSeconds:0}s.", 504);
        }
        catch (WebSocketException ex)
        {
            throw new HomeAssistantException($"Could not reach Home Assistant's websocket at {uri}: {ex.Message}", 503, ex);
        }
        finally
        {
            if (socket.State == WebSocketState.Open)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                }
                catch (WebSocketException)
                {
                    // The command already produced its answer; a failed goodbye is not the caller's problem.
                }
            }
        }
    }

    // HA's error codes are strings; the two a caller acts on differently keep their HTTP meaning.
    // Any other names the command by its own type: a calendar's and a sensor's statistics are refused alike here.
    private static HomeAssistantException CommandFailure(JsonObject command, JsonNode? error)
    {
        var code = error?["code"]?.GetValue<string>() ?? "unknown_error";
        var message = error?["message"]?.GetValue<string>() ?? "no reason given";
        return code switch
        {
            "not_found" => new HomeAssistantNotFoundException($"Home Assistant returned 404: {message}"),
            "unauthorized" => new HomeAssistantUnauthorizedException("Home Assistant rejected the access token (401)."),
            _ => new HomeAssistantException($"Home Assistant rejected {command["type"]} ({code}): {message}")
        };
    }

    private Uri WebSocketUri()
    {
        var http = home
                   ?? throw new HomeAssistantException("The Home Assistant client has no base address.");
        var builder = new UriBuilder(http)
        {
            Scheme = http.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = "/api/websocket",
            Query = ""
        };
        return builder.Uri;
    }
}
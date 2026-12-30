using System.Text.Json.Nodes;
using McpChannelVoice.Services.WyomingProtocol;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpChannelVoice;

public class WyomingClientTests
{
    // Each event is a write of its own, so with Nagle's algorithm on the start of a reply's audio is
    // acknowledged before any of the audio is sent: up to 40 ms before the first word, and more over a
    // satellite's Wi-Fi.
    [Fact]
    public async Task AudioAfterItsStart_IsNotHeldBackByTheHubsSocket()
    {
        var start = WyomingEvent.Header("audio-start", new JsonObject { ["rate"] = 22050, ["width"] = 2, ["channels"] = 1 });
        var chunk = WyomingEvent.WithPayload(
            "audio-chunk", new JsonObject { ["rate"] = 22050, ["width"] = 2, ["channels"] = 1 }, new byte[882]);
        using var both = new MemoryStream();
        var writer = new WyomingWriter(both);
        await writer.WriteAsync(start, CancellationToken.None);
        await writer.WriteAsync(chunk, CancellationToken.None);
        await using var satellite = new AnsweringListener((int)both.Length, "{\"type\":\"played\"}\n"u8.ToArray());
        await using var client = new WyomingClient();
        await client.ConnectAsync("127.0.0.1", satellite.Port, CancellationToken.None);
        await using var answers = client.ReadAllAsync(CancellationToken.None).GetAsyncEnumerator();

        var fastest = await DelayedAck.FastestMsAsync(async () =>
        {
            await client.WriteAsync(start, CancellationToken.None);
            await client.WriteAsync(chunk, CancellationToken.None);
            (await answers.MoveNextAsync()).ShouldBeTrue();
        });

        fastest.ShouldBeLessThan(DelayedAck.FloorMs, "the audio waited on the satellite's delayed acknowledgement of its start");
    }
}
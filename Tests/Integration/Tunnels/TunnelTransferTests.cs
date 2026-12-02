using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Tunnel;
using Domain.Outposts;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Tools.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Infrastructure.Tunnels;
using Mcp.Hosting;
using Mcp.Hosting.Tunnel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Integration.Tunnels;

// What is large enough to be cut partway, over a tunnel that then pauses: every Kestrel it passes through
// has half of it and is sent nothing more, or has written what nobody takes.
public class TunnelTransferTests(RedisFixture redis) : TunnelTransferBase(redis), IClassFixture<RedisFixture>
{
    private const string PageTag = "page";

    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(30);

    // Everything at once over one pause, which has to be a real one: Kestrel times these by its own clock.
    // It holds a request to an average of 240 bytes a second after its first five, so one that had brought
    // megabytes is ahead for hours. It is the small one that it ends within seconds: a call whose head
    // arrived and whose body had hardly begun. A response has the same average, and cannot be stalled
    // until far more of it than a pause costs has been written.
    [Fact]
    public async Task WhatWasCutPartway_FinishesWholeAndOnce_AfterAFullMinutesPause()
    {
        var pages = TestPort.GetAvailable();
        var bridge = TestPort.GetAvailable();
        var lemonade = TestPort.GetAvailable();
        var uploads = 0;
        await using var sandbox = await StartAsync(
            HouseholdServerNames.Sandbox,
            new Dictionary<string, int> { [BackCallProtocol.VfsBridge] = bridge },
            new Dictionary<string, int> { [PageTag] = pages },
            app =>
            {
                app.MapPost("/upload", async (HttpContext http) =>
                {
                    Interlocked.Increment(ref uploads);
                    http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
                    return Convert.ToHexString(await SHA256.HashDataAsync(http.Request.Body, http.RequestAborted));
                });
                app.MapGet("/whole", (HttpContext http) => WriteAsync(http, chunk: Size));
                app.MapGet("/pieces", (HttpContext http) => WriteAsync(http, chunk: 1024));
            });
        await using var voice = await StartAsync(
            HouseholdServerNames.Voice, new Dictionary<string, int> { [BackCallProtocol.Lemonade] = lemonade });
        OpenTunnel[] openings = [Opening(HouseholdServerNames.Sandbox), Opening(HouseholdServerNames.Voice)];
        using var toServer = new HttpClient(_relay.Registry.StreamsTo(_household, HouseholdServerNames.Sandbox, PageTag))
        {
            BaseAddress = new Uri("http://sandbox.tunnel"), Timeout = Timeout.InfiniteTimeSpan
        };
        using var toLemonade = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{lemonade}"), Timeout = Timeout.InfiniteTimeSpan
        };
        var disk = new ActingDisk();
        var call = _relay.Bridge.Mint(
            BridgeFixtures.Registry((disk, "/notes", null)), BridgeFixtures.Everything, null, null);

        var body = Content();
        var rest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var small = body[..4096];
        (string What, byte[] Body, int Arrives)[] requests =
            [
                ("large", body, Size / 2), ("small", small, 100), ("small with only its head", small, 0),
                // More than the gateway's client gathers before it sends any of it on, and less than a minute's
                // worth: of these, the one that the agent's own route has begun to read.
                ("half gathered", body[..12_000], 8_000)
            ];
        var uploading = requests
            .Select(r => (r.What, r.Body, Response: toServer.PostAsync("/upload", new CutContent(r.Body, r.Arrives, rest.Task))))
            .ToList();
        var writes = new List<(string What, byte[] Body, int Arrives, string File, TcpClient Daemon)>();
        foreach (var (what, content, arrives) in requests)
        {
            var file = $"late-{writes.Count}.bin";
            var daemon = new TcpClient { NoDelay = true };
            await daemon.ConnectAsync(IPAddress.Loopback, bridge);
            await daemon.GetStream().WriteAsync((byte[])
            [
                .. Encoding.ASCII.GetBytes(
                    $"POST {BackCallTargets.BridgeRoute}/write?path=/notes/{file}&new=true HTTP/1.1\r\nHost: bridge\r\n"
                    + $"Authorization: Bearer {call.Token}\r\nConnection: close\r\nContent-Length: {content.Length}\r\n\r\n"),
                .. content.AsSpan(0, arrives)
            ]);
            writes.Add((what, content, arrives, file, daemon));
        }

        var answers = await Task.WhenAll(
            BeginAsync(toServer, HttpMethod.Get, "/whole"),
            BeginAsync(toServer, HttpMethod.Get, "/pieces"),
            BeginAsync(toLemonade, HttpMethod.Post, "/v1/audio/speech"));
        await Eventually.Until(() => Volatile.Read(ref uploads) == requests.Length, "the uploads begin");
        await Eventually.Settle();

        _link.Down = true;
        _link.Cut();
        await Eventually.Until(() => openings.All(o => o.IsPaused), "the relay notices");
        await Task.Delay(TimeSpan.FromMinutes(1));
        openings.ShouldAllBe(o => o.IsPaused);
        _link.Down = false;
        await Eventually.Until(() => openings.All(o => o.IsConnected), "the tunnels are carried on");
        rest.SetResult();

        // Each on its own, so one that was ended does not hide the others.
        var problems = new List<string>();
        foreach (var (what, content, response) in uploading)
        {
            await CheckAsync($"a {what} request to the server", problems, async () =>
            {
                using var answer = await response;
                (await answer.Content.ReadAsStringAsync()).ShouldBe(Convert.ToHexString(SHA256.HashData(content)));
            });
        }

        foreach (var (what, content, arrives, file, daemon) in writes)
        {
            using var connection = daemon;
            await CheckAsync($"a {what} write through the bridge", problems, async () =>
            {
                await connection.GetStream().WriteAsync(content.AsMemory(arrives));
                using var reader = new StreamReader(connection.GetStream());
                (await reader.ReadToEndAsync()).ShouldStartWith("HTTP/1.1 200");
                SHA256.HashData(Encoding.Latin1.GetBytes(disk.Files[file])).ShouldBe(SHA256.HashData(content));
            });
        }

        uploads.ShouldBe(requests.Length, "none was sent again");
        disk.Changes.Count.ShouldBeLessThanOrEqualTo(writes.Count, "none was made twice");
        foreach (var (what, answer) in new[]
                     { "an answer in one write", "an answer in many small writes", "a back-call's answer in many small writes" }
                     .Zip(answers))
        {
            await CheckAsync(what, problems, async () =>
                (await SHA256.HashDataAsync(answer)).ShouldBe(SHA256.HashData(body.AsSpan(1))));
        }

        problems.ShouldBeEmpty();
        foreach (var port in new[] { pages, bridge, lemonade })
        {
            TestPort.Release(port);
        }
    }

    // With no limit on how slowly it comes, what ends a request that stalls is its tunnel, or its caller.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestThatStalls_EndsWithItsTunnelOrItsCaller(bool byCaller)
    {
        var pages = TestPort.GetAvailable();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartAsync(
            "vault", listeners: new Dictionary<string, int> { [PageTag] = pages }, routes: app => app.MapPost("/upload", async (HttpContext http) =>
            {
                begun.SetResult();
                try
                {
                    await http.Request.Body.CopyToAsync(Stream.Null, http.RequestAborted);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or Microsoft.AspNetCore.Http.BadHttpRequestException)
                {
                    ended.SetResult();
                }
            }));
        var opening = Opening("vault");
        using var client = new HttpClient(_relay.Registry.StreamsTo(_household, "vault", PageTag))
        {
            BaseAddress = new Uri("http://vault.tunnel")
        };
        using var caller = new CancellationTokenSource();
        var upload = client.PostAsync(
            "/upload", new CutContent(new byte[64 * 1024], 100, Task.Delay(Timeout.Infinite, caller.Token)), caller.Token);
        await begun.Task.WaitAsync(_promptly);
        await Eventually.Settle();
        ended.Task.IsCompleted.ShouldBeFalse();

        if (byCaller)
        {
            await caller.CancelAsync();
        }
        else
        {
            await opening.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Revoked);
        }

        await ended.Task.WaitAsync(_promptly);
        await caller.CancelAsync();
        await Should.ThrowAsync<Exception>(upload);
        TestPort.Release(pages);
    }

    // Said once by the host, for every listener of a server on a tunnel, and for none of one that is
    // dialled. What a server sets for itself is still its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAServerOnATunnel_TakesARequestHoweverSlowly(bool tunnelled)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(options => options.Limits.MaxRequestBodySize = 1234);
        builder.Services.AddMcpHost(new Settings(tunnelled
            ? new McpGateSettings { Tunnel = TunnelledServer.Quick(_link.Hub, "a-credential", "vault") }
            : McpTestSecret.Gate));
        await using var app = builder.Build();

        var limits = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;

        (limits.MinRequestBodyDataRate is null).ShouldBe(tunnelled);
        limits.MaxRequestBodySize.ShouldBe(1234);
    }

    // ---- what the tests share

    private sealed record Settings(McpGateSettings Mcp) : IMcpHostSettings;

    private async Task<TunnelledServer> StartAsync(
        string name, Dictionary<string, int>? backCalls = null, IReadOnlyDictionary<string, int>? listeners = null,
        Action<WebApplication>? routes = null)
    {
        var credential = (await _accounts.MintTunnelCredentialAsync(_household, name)).Credential;
        var server = await TunnelledServer.StartAsync(
            _link.Hub, credential, name, backCalls, listeners: listeners, routes: routes);
        await Eventually.Until(
            () => server.IsAdmitted && _relay.Registry.Find(_household, name) is not null, $"{name}'s tunnel opens");
        return server;
    }

    // Read as far as its first byte, so that it has begun and is then left unread.
    private static async Task<Stream> BeginAsync(HttpClient client, HttpMethod method, string path)
    {
        using var request = new HttpRequestMessage(method, path);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var answer = await response.Content.ReadAsStreamAsync();
        await answer.ReadExactlyAsync(new byte[1]);
        return answer;
    }

    private static async Task CheckAsync(string what, List<string> problems, Func<Task> check)
    {
        try
        {
            await check().WaitAsync(_promptly);
        }
        catch (Exception ex)
        {
            problems.Add($"{what}: {ex.GetType().Name} {ex.Message.ReplaceLineEndings(" ")}");
        }
    }

    // So much of it, after the request's head, and the rest once it is let.
    private sealed class CutContent(byte[] body, int arrives, Task rest) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(body.AsMemory(0, arrives));
            await stream.FlushAsync();
            await rest;
            await stream.WriteAsync(body.AsMemory(arrives));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = body.Length;
            return true;
        }
    }
}
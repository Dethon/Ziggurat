using System.Net;
using System.Net.Http.Json;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Channels;
using McpServerHomeAssistant.Modules;
using McpServerHomeAssistant.Services;
using McpServerHomeAssistant.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Tests.Eval.Fixtures;

namespace Tests.Integration.Fixtures;

// The Home Assistant server as a household runs it, in process over a fake home: its watches (/watchers)
// written as the home's automations, and the callback the home's rest_command posts a watch's fire to,
// which the agent's channel connection then reads off the server.
public sealed class HomeWatchServer : IAsyncDisposable
{
    public const string AnnounceToken = "secret";

    private readonly WebApplication _app;
    private readonly int _port;

    private HomeWatchServer(WebApplication app, int port)
    {
        _app = app;
        _port = port;
    }

    public string Endpoint => $"http://localhost:{_port}/mcp";

    // The server's own services, for a test that writes a watch the agent did not.
    public IServiceProvider Services => _app.Services;

    public static async Task<HomeWatchServer> StartAsync(CancellationToken ct)
    {
        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            builder.Services.ConfigureMcp(new McpSettings
            {
                HomeAssistant = new HomeAssistantConfiguration { BaseUrl = "http://home-assistant.test", Token = FakeHomeAssistant.Token },
                Announce = new AnnounceTokenSettings { Token = AnnounceToken },
                Delivery = TestDelegations.Delivery,
                Mcp = McpTestSecret.Gate
            });
            var home = new FakeHomeAssistant();
            builder.Services.AddHttpClient(nameof(IHomeAssistantClient)).ConfigurePrimaryHttpMessageHandler(() => home);
            var built = builder.Build();
            built.MapMcp("/mcp");
            WatchFiredEndpoint.Map(built);
            return built;
        });
        return new HomeWatchServer(app, port);
    }

    // The home's rest_command posting a watch's callback (`callback`, the body it posts), and the message the
    // agent's channel connection reads off the server for it, as the connection hands it on.
    public async Task<ChannelMessageNotification> FireAsync(object callback, CancellationToken ct)
    {
        await using var connection = new McpChannelConnection(
            "homeassistant", healthCheckInterval: TimeSpan.FromMilliseconds(200),
            healthCheckTimeout: TimeSpan.FromSeconds(30), mcpSecret: McpTestSecret.Value,
            callTokens: McpTestSecret.CallTokens);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var run = connection.RunAsync(Endpoint, () => [new AgentCatalogEntry("jonas", "Jonas", "the assistant")], stop.Token);
        var reading = connection.Messages.FirstAsync(stop.Token).AsTask();

        using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{_port}") };
        http.DefaultRequestHeaders.Add(WatchFiredEndpoint.TokenHeader, AnnounceToken);
        await Eventually.Until(async () =>
        {
            var response = await http.PostAsJsonAsync(WatchFiredEndpoint.Path, callback, ct);
            return response.StatusCode == HttpStatusCode.Accepted;
        }, "the agent's first poll to register it, so the fire is accepted");

        var message = await reading;
        await stop.CancelAsync();
        try
        {
            await run;
        }
        catch (OperationCanceledException)
        {
        }

        return new ChannelMessageNotification
        {
            ConversationId = message.ConversationId,
            Sender = message.Sender,
            Content = message.Content,
            FireReport = message.FireReport,
            AgentId = message.AgentId,
            UserId = message.UserId,
            Principal = message.Principal,
            Delegation = message.Delegation,
            ReplyTo = message.ReplyTo,
            Origin = message.Origin
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(CancellationToken.None);
        await _app.DisposeAsync();
        TestPort.Release(_port);
    }
}
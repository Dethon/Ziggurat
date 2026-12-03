using System.Net;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using McpServerScheduling.Modules;
using McpServerScheduling.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Tests.Integration.Fixtures;

public class McpSchedulingServerFixture : IAsyncLifetime
{
    private RedisLease _redis = null!;
    private IHost _host = null!;

    public string McpEndpoint { get; private set; } = null!;

    // The server's own services, for a test that reads what a write left in its store or composes
    // the fire its dispatcher would send.
    public IServiceProvider Services => _host.Services;

    public async Task InitializeAsync()
    {
        // The scheduling server only stores keys, so it takes a database on the shared pool like
        // any other class — the connection string carries it.
        _redis = (await RedisPool.GetAsync(RedisPool.KeysPool)).LeaseDatabase();

        var settings = new SchedulingSettings
        {
            RedisConnectionString = _redis.ConnectionString,
            DispatchIntervalSeconds = 3600,
            Delivery = new DeliverySettings { DefaultDeliverTo = ["signalr"] },
            Mcp = McpTestSecret.Gate
        };

        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            builder.Services.ConfigureScheduling(settings);
            // No accounts service here: every household's schedules are read in this machine's zone, as
            // the server read them before households had one. A household's own is CallHouseholdTests'.
            builder.Services.Replace(ServiceDescriptor.Singleton<IHouseholdConfiguration>(new EveryHouseholdIn(TimeZoneInfo.Local, [new HouseholdAgentName("jonas", "Jonas", "test agent")])));

            var built = builder.Build();
            built.MapMcp("/mcp");

            built.Services.GetRequiredService<IMutableAgentCatalog>()
                .Replace([new AgentCatalogEntry("jonas", "Jonas", "test agent")]);
            return built;
        });
        _host = app;

        McpEndpoint = $"http://localhost:{port}/mcp";
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();

        await using var connection = await _redis.ConnectAsync();
        await connection.GetServer(connection.GetEndPoints()[0]).FlushDatabaseAsync(_redis.Database);
        _redis.Return();
    }
}
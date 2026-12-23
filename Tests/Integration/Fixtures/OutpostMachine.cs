using System.Net;
using Domain.DTOs.Tunnel;
using McpServerOutpost.Modules;
using McpServerOutpost.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Integration.Fixtures;

// One machine running the outpost, served by the binary's own ConfigureMcp and listening where the
// binary listens — loopback, on a port nothing dials — so the tunnel it opens by itself is the only
// way to reach it, and what the agent reads off it (the machine address, the jail, the shell) is what
// a real outpost publishes.
internal sealed class OutpostMachine : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly int _port;

    private OutpostMachine(WebApplication app, int port, string workingDirectory)
    {
        _app = app;
        _port = port;
        WorkingDirectory = workingDirectory;
    }

    public string WorkingDirectory { get; }

    // How much its end of the tunnel holds of what it has sent or is to send.
    public long Held => _app.Services.GetRequiredService<Mcp.Hosting.Tunnel.TunnelLink>().Held;

    // Whether the relay has admitted its tunnel as far as the machine knows.
    public bool IsAdmitted => _app.Services.GetRequiredService<Mcp.Hosting.Tunnel.TunnelLink>().IsAdmitted;

    public static async Task<OutpostMachine> StartAsync(
        string hub, string credential, string name, bool jailed = false, bool exec = false)
    {
        var workingDirectory = Directory.CreateTempSubdirectory($"outpost-{name}-").FullName;
        var settings = new OutpostSettings
        {
            Name = name,
            WorkingDirectory = workingDirectory,
            Jailed = jailed,
            Exec = exec,
            Hub = hub,
            Credential = credential,
            // Quick to come back, so a test waits on the reconnect rather than the schedule.
            TunnelPolicy = new TunnelSettings
            {
                ReconnectAfter = TimeSpan.FromMilliseconds(50),
                ReconnectAtMost = TimeSpan.FromMilliseconds(200)
            }
        };
        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            builder.Services.ConfigureMcp(settings);
            var built = builder.Build();
            built.MapMcp("/mcp");
            return built;
        });
        return new OutpostMachine(app, port, workingDirectory);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        TestPort.Release(_port);
        Directory.Delete(WorkingDirectory, recursive: true);
    }
}
using System.Globalization;
using System.Text.RegularExpressions;
using Agent.Modules;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Infrastructure.Clients.Channels;
using Mcp.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.Mcp.Hosting;

// How a tunnel is kept alive and brought back is one answer for every server built on the hosting
// library and for the relay at the other end: a shared policy file beside its type in Domain, read
// into the gate settings each already binds, ahead of the environment that carries a site's hub and
// credential.
public class TunnelPolicyFileTests
{
    private sealed record HostSettings
    {
        public McpGateSettings Mcp { get; init; } = new();
    }

    public static TheoryData<string> Hosts => ["server", "agent"];

    [Theory]
    [MemberData(nameof(Hosts))]
    public void EveryTunnelEnd_ReadsTheSharedFileBeforeTheEnvironment(string host)
    {
        var configBuilder = new ConfigurationManager();
        configBuilder.AddEnvironmentVariables();
        var tunnel = host == "server"
            ? configBuilder.BindSettings<HostSettings>().Mcp.Tunnel
            : configBuilder.GetSettings().Mcp.Tunnel;
        var sources = configBuilder.Sources.ToList();

        var file = sources.FindIndex(source => source is JsonConfigurationSource json && json.Path == TunnelSettings.FileName);
        var environment = sources.FindLastIndex(source => source is EnvironmentVariablesConfigurationSource);

        file.ShouldBeGreaterThanOrEqualTo(0, $"the {host} should read {TunnelSettings.FileName}");
        file.ShouldBeLessThan(environment, $"the {host} should read the environment after the shared file");
        configBuilder["mcp:tunnel:reconnectAtMost"].ShouldBe("00:01:00");
        tunnel.ReconnectAtMost.ShouldBe(TimeSpan.FromMinutes(1));
        tunnel.IsConfigured.ShouldBeFalse("a server is dialled as before until a site gives it a hub and a credential");

        // An outpost is installed as a binary alone, with no file beside it, and keeps its tunnel by the
        // type's own values: the two say the same.
        configBuilder.GetSection("mcp:tunnel").GetChildren().Select(c => c.Key).ShouldBe(
            [
                "keepAlive", "keepAliveTimeout", "reconnectAfter", "reconnectAtMost",
                "resumeWait", "resumeRetryAtMost", "resumableKeepAlive", "resumableKeepAliveTimeout"
            ],
            ignoreOrder: true);
        tunnel.ShouldBe(new TunnelSettings { BackCalls = tunnel.BackCalls });
    }

    // An operation a sandbox command makes on a mount is given up on by the daemon after this long. One
    // the connection dropped under has to be carried on, or have failed, before that: the server takes
    // its time to notice the drop, and then waits.
    [Fact]
    public void AnOperationOverATunnelThatDropped_IsSettledBeforeTheSandboxGivesUpOnIt()
    {
        var http = File.ReadAllText(
            Path.Combine(TestHelpers.FindSolutionRoot(), "sandbox-runtime", "src", "vfs", "http.rs"));
        var within = TimeSpan.FromSeconds(int.Parse(
            Regex.Match(http, @"timeout_global\(Some\(Duration::from_secs\((\d+)\)\)\)").Groups[1].Value,
            CultureInfo.InvariantCulture));
        var tunnel = new TunnelSettings();

        (tunnel.KeepAlive + tunnel.KeepAliveTimeout + tunnel.ResumeWait).ShouldBeLessThan(within);
    }

    // A channel's health check that fails says its server has gone, unless its tunnel is known to have
    // dropped. So a silent drop is noticed before a check it began under can give up.
    [Fact]
    public void TheRelayNoticesASilentDrop_BeforeAChannelsHealthCheckGivesUp()
    {
        var tunnel = new TunnelSettings();

        (tunnel.ResumableKeepAlive + tunnel.ResumableKeepAliveTimeout).ShouldBeLessThan(McpChannelConnection.HealthCheckInterval);
    }

    // The relay pings a tunnel that can be carried on more often than a server does, so it starts
    // waiting first. A server that only then notices a silent drop still has to be in time.
    [Fact]
    public void AServerThatNoticesASilentDropLast_IsStillInTimeToCarryTheTunnelOn()
    {
        var tunnel = new TunnelSettings();

        tunnel.ResumeWait.ShouldBeGreaterThanOrEqualTo(
            tunnel.KeepAlive + tunnel.KeepAliveTimeout + 3 * tunnel.ResumeRetryAtMost);
    }
}
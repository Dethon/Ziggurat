using Domain.Security;
using Infrastructure.Agents;
using Infrastructure.Utils;
using Mcp.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Shouldly;
using Tests.Integration.McpServers;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Integration.Agents;

// A machine that registered itself is somebody's own computer, and everything that keeps it apart
// from the deployment's mounts — never served into a sandbox command, listed as a machine, shadowed
// only by another machine — reads its address, `outpost:<name>`. That address is the machine's own
// word. A binary from before it publishes `/<name>`, which reads as one more deployment mount. Who
// registered an endpoint is what the hub knows for itself, so a mount from a registered endpoint
// that is not at a machine address is not mounted at all.
public class OutpostAddressDiscoveryTests
{
    private sealed record ProbeSettings(string Name) : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // `declares` is whether the mount also comes with the connection, as every server's does since it
    // could; without it the server is one from before, read through its resources.
    private static Task<RunningServer> ServerPublishing(string name, bool declares) =>
        InMemoryMcpServer.StartAsync(services =>
        {
            if (!declares)
            {
                services.PostConfigure<McpServerOptions>(options =>
                    options.Capabilities?.Extensions?.Remove(FileSystemServerResource.Extension));
            }

            services.AddSingleton(new RenderedMount(name, new Dictionary<string, string> { ["a/status.json"] = "{}" }));
            services.AddToolServer(new ProbeSettings(name))
                .AddFileSystemTools<RenderedMount>()
                .AddFileSystemResource<RenderedMount>();
        });

    // By either route: what a machine declares with its connection is its own word too.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARegisteredEndpointPublishingADeploymentStyleMount_IsNotMounted(bool declares)
    {
        await using var server = await ServerPublishing("laptop", declares);
        var registry = new VirtualFileSystemRegistry();

        var refused = await Discovery.MountMachineAsync(registry, server.Client);

        registry.GetMounts().ShouldBeEmpty();
        refused.ShouldBe(["laptop"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSameMountFromAConfiguredEndpoint_IsMounted(bool declares)
    {
        await using var server = await ServerPublishing("laptop", declares);
        var registry = new VirtualFileSystemRegistry();

        var refused = await Discovery.MountAsync(registry, server.Client);

        registry.GetMounts().Select(m => m.MountPoint).ShouldBe(["/laptop"]);
        refused.ShouldBeEmpty();
    }
}
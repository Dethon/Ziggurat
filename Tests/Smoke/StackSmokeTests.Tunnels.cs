using System.Net;
using System.Net.WebSockets;
using Domain.DTOs.Tunnel;
using Infrastructure.Tunnels;
using Shouldly;
using Tests.Unit.Deployment;

namespace Tests.Smoke;

public sealed partial class StackSmokeTests
{
    // The sandbox runs what the model writes, so it reaches the agent's exec bridge over its own tunnel
    // alone, which answers an unsigned call 401.
    [SkippableFact]
    public async Task TheSandbox_ReachesTheAgentsBridgeThroughItsTunnel_AndNothingBesideIt()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var sandbox = await SmokeStack.KitContainerAsync("mcp-sandbox");
        string[] beside =
        [
            "agent", "accounts", "redis", "caddy", "mcp-sugary", "mcp-channel-signalr", "webui", "observability",
            "camoufox", "mcp-websearch", "mcp-vault", "mcp-library", "mcp-printer"
        ];
        var reached = await Task.WhenAll(beside.Select(async name =>
            (name, (await SmokeStack.TryDockerAsync("exec", sandbox, "getent", "hosts", name)).ExitCode)));
        var bridge = DeploymentFiles.KitCompose().Service("mcp-sandbox").Environment["VFSBRIDGEURL"];

        reached.Where(r => r.ExitCode == 0).Select(r => r.name).ShouldBeEmpty();
        (await SmokeStack.DockerAsync("exec", sandbox, "curl", "-sS", "-o", "/dev/null", "-w", "%{http_code}",
            "-X", "POST", $"{bridge}/attr?path=/")).ShouldBe("401");
    }

    [SkippableFact]
    public async Task TheKitsServers_AreConnectedThroughTheirTunnels_AndNotOnTheDeploymentsNetwork()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        await KitConnectedAsync();
        var services = DeploymentFiles.KitCompose().Services.Values
            .Where(s => s.Environment.ContainsKey("MCP__TUNNEL__SERVERNAME"))
            .Select(s => s.Name);
        var resolved = await Task.WhenAll(services.Select(async name =>
            (name, (await SmokeStack.TryDockerAsync("exec", SmokeStack.Inside, "curl", "-sS", "--max-time", "5",
                $"http://{name}:8080/mcp")).Output)));

        // An unknown name falls through to the host's resolver, which may time out rather than say so.
        resolved.Where(r => !r.Output.Contains("Could not resolve host", StringComparison.Ordinal)
                            && !r.Output.Contains("Resolving timed out", StringComparison.Ordinal))
            .Select(r => r.name).ShouldBeEmpty();
    }

    // Let through the proxy's route and refused by the relay, with the reason as the close.
    [SkippableFact]
    public async Task AForgedTunnelCredential_IsRefusedAtTheTunnelRoute()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var since = DateTimeOffset.UtcNow;
        await KitConnectedAsync();
        var vault = (await SmokeStack.DockerAsync("exec", await SmokeStack.KitContainerAsync("mcp-vault"),
            "printenv", "MCP__TUNNEL__CREDENTIAL")).Trim();

        (await TunnelClosedAsync("vault", "not-a-credential")).ShouldBe(
            (WebSocketCloseStatus.PolicyViolation, nameof(TunnelCredentialRefusal.Unknown)));
        (await TunnelClosedAsync("printer", vault)).ShouldBe(
            (WebSocketCloseStatus.PolicyViolation, nameof(TunnelCredentialRefusal.AnotherServer)));
        // An outpost is one only because its credential was minted for outpost-<NAME>.
        (await TunnelClosedAsync(SmokeStack.Outpost, vault)).ShouldBe(
            (WebSocketCloseStatus.PolicyViolation, nameof(TunnelCredentialRefusal.AnotherServer)));
        (await stack.ConnectedKitServersAsync()).ShouldContain("vault");
        // A minted credential's refusal is its household's on the dashboard; only the forged one is the deployment's.
        await Eventually.Until(async () => (await ErrorsAsync(stack.Home, since))
                .Any(e => e.ErrorType == TunnelRelay.RefusedErrorType && e.Message.Contains(stack.Home, StringComparison.Ordinal)
                          && e.Message.Contains(nameof(TunnelCredentialRefusal.AnotherServer), StringComparison.Ordinal)),
            "the vault's credential presented for another server, refused under the home",
            TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(2));
        (await ErrorsAsync("deployment", since)).ShouldContain(e => e.ErrorType == TunnelRelay.RefusedErrorType
            && e.Message.Contains(nameof(TunnelCredentialRefusal.Unknown), StringComparison.Ordinal));
    }

    // A link nobody minted is the web search's own 410, not the relay's offline page.
    [SkippableFact]
    public async Task TheBrowsePages_AnswerThroughTheTunnel_AndTheBrowseServersMcpIsNotOnTheirListener()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        await KitConnectedAsync();
        var page = await SendAsync(HttpMethod.Get, stack.MainHost, $"{BrowsePagePath.For(stack.Home)}/handoff/{Guid.NewGuid():N}", accept: "text/html");

        page.StatusCode.ShouldBe(HttpStatusCode.Gone);
        (await page.Content.ReadAsStringAsync()).ShouldContain("This link has been used or has run out");
        // The household's server is not trusted on this origin, whatever CSP it sent.
        page.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem().ShouldBe(BrowsePagePolicy.ContentSecurityPolicy);
        (await SmokeStack.FromInsideTheKitAsync(HttpMethod.Get, $"http://{BrowseServerListeners.Service}:{BrowseServerListeners.Mcp}{BrowsePagePath.For(stack.Home)}/handoff/x"))
            .Status.ShouldBe(HttpStatusCode.NotFound);
        (await SmokeStack.FromInsideTheKitAsync(HttpMethod.Post, $"http://{BrowseServerListeners.Service}:{BrowseServerListeners.Pages}/mcp"))
            .Status.ShouldBe(HttpStatusCode.NotFound);
    }

    // Opens the tunnel route through Caddy as a household's server would.
    private async Task<(WebSocketCloseStatus? Status, string? Reason)> TunnelClosedAsync(string server, string credential)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {credential}");
        socket.Options.SetRequestHeader(TunnelProtocol.ServerHeader, server);
        using var invoker = new HttpMessageInvoker(SmokeStack.Handler());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await socket.ConnectAsync(new Uri($"wss://{stack.MainHost}{TunnelProtocol.Path}"), invoker, timeout.Token);

        var buffer = new byte[4096];
        WebSocketReceiveResult received;
        do
        {
            received = await socket.ReceiveAsync(buffer, timeout.Token);
        }
        while (received.MessageType != WebSocketMessageType.Close);

        return (socket.CloseStatus, socket.CloseStatusDescription);
    }
}
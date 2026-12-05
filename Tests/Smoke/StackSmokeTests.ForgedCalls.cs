using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Channel;
using Domain.Security;
using Domain.Security.Signing;
using Shouldly;
using Tests.Unit.Deployment;

namespace Tests.Smoke;

public sealed partial class StackSmokeTests
{
    // Holding a server's credential lets a container talk to it; only the agent's signature says who a
    // call acts for. A foreign key refused as unknown, not as keys it could not fetch, says each server
    // reached the agent's JWKS.
    [SkippableFact]
    public async Task AForgedCallFromInsideTheNetwork_IsRefusedByEveryServer()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var servers = await GatedServersAsync();
        // So a regression cannot shrink "every" to one. The home's servers are the kit's (below).
        servers.ShouldBe(["mcp-idealista", "mcp-channel-signalr", "mcp-scheduling", "mcp-timers", "mcp-sugary", "mcp-apps"],
            ignoreOrder: true);

        var refusals = await Task.WhenAll(servers.Select(async server => await ForgedCallsAsync(
            server, (await SmokeStack.DockerAsync("exec", server, "printenv", "MCP__SHAREDSECRET")).Trim(),
            audience: server, SmokeStack.FromInsideAsync, $"http://{server}:8080/mcp")));

        ShouldAllBeRefused(refusals);
    }

    // Each with its own tunnel credential, signed for its synthetic address; a foreign key refused as
    // unknown says the agent's keys reached each server over its tunnel.
    [SkippableFact]
    public async Task AForgedCallFromInsideTheKitsNetwork_IsRefusedByEveryKitServer()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        await KitConnectedAsync();
        // The sandbox is on a network of its own, which no other container of the kit's is on.
        var servers = DeploymentFiles.KitCompose().Services.Values
            .Where(s => s.Environment.ContainsKey("MCP__TUNNEL__SERVERNAME") && s.Networks.Contains("kit"))
            .Select(s => (Service: s.Name, Name: s.Environment["MCP__TUNNEL__SERVERNAME"]))
            .Where(s => SmokeStack.KitServers.Contains(s.Name))
            .ToList();
        servers.Select(s => s.Name).ShouldBe(["websearch", "vault", "library", "printer"], ignoreOrder: true);

        var refusals = await Task.WhenAll(servers.Select(async server =>
        {
            var container = await SmokeStack.KitContainerAsync(server.Service);
            var credential = (await SmokeStack.DockerAsync("exec", container, "printenv", "MCP__TUNNEL__CREDENTIAL")).Trim();
            var port = server.Service == BrowseServerListeners.Service ? BrowseServerListeners.Mcp : 8080;
            return await ForgedCallsAsync(server.Service, credential, ServerAddress.Tunnelled(stack.Home, server.Name).Name,
                SmokeStack.FromInsideTheKitAsync, $"http://{server.Service}:{port}/mcp");
        }));

        ShouldAllBeRefused(refusals);
    }

    // The servers the agent dials on the deployment's network that this stack runs (MCP__AUDIENCE in compose).
    private static async Task<IReadOnlyList<string>> GatedServersAsync()
    {
        var running = (await SmokeStack.DockerAsync("ps", "--filter", "label=com.docker.compose.project=jackbot-smoke",
            "--format", "{{.Names}}")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return DeploymentFiles.Compose().Services.Values
            .Where(s => s.Environment.ContainsKey("MCP__AUDIENCE") && s.Networks.Contains("jackbot") && running.Contains(s.Name))
            .Select(s => s.Name)
            .ToList();
    }

    private static async Task<(string Server, string Missing, string Garbage, string ForeignKey)> ForgedCallsAsync(
        string server, string credential, string audience, Inside from, string url)
    {
        var signed = new TokenSigner(TestSigningKeys.Store(TestSigningKeys.Agent)).Sign(
            IdentityClaims.Person(SomebodyElse, SomebodyElse, ChannelIds.SignalR, ["owner"])
                .Stamped(TokenIssuers.Agent, audience, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2)));
        return (server,
            await ForgedCallAsync(from, url, credential, token: null),
            await ForgedCallAsync(from, url, credential, token: "not.a-token"),
            await ForgedCallAsync(from, url, credential, signed));
    }

    private static void ShouldAllBeRefused(IEnumerable<(string Server, string Missing, string Garbage, string ForeignKey)> refusals) =>
        refusals.ShouldSatisfyAllConditions(refusals.SelectMany(r => new Action[]
        {
            () => r.Missing.ShouldContain("Refused (Missing)", customMessage: r.Server),
            () => r.Garbage.ShouldContain("Refused (Malformed)", customMessage: r.Server),
            () => r.ForeignKey.ShouldContain("Refused (UnknownKey)", customMessage: r.Server)
        }).ToArray());

    private delegate Task<InsideAnswer> Inside(
        HttpMethod method, string url, IReadOnlyDictionary<string, string>? headers, string? body);

    // A tools/call as the agent would send it, the stateless protocol's per-request metadata included,
    // but signed by nobody the server trusts.
    private static async Task<string> ForgedCallAsync(Inside from, string url, string credential, string? token)
    {
        var context = new ConversationContext("jonas", "smoke-forged", SomebodyElse, new ReplyTarget(ChannelIds.SignalR, "smoke-forged"),
            Principal: new Principal(ChannelIds.SignalR, SomebodyElse, new Account(SomebodyElse, SomebodyElse)));
        var meta = new JsonObject
        {
            [ChannelProtocol.ConversationContextMetaKey] = JsonSerializer.SerializeToNode(context, ChannelProtocol.SerializerOptions),
            ["io.modelcontextprotocol/protocolVersion"] = ProtocolVersion,
            ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "smoke", ["version"] = "1" },
            ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
        };
        if (token is not null)
        {
            meta[ChannelProtocol.CallTokenMetaKey] = token;
        }

        var call = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "fs_info", ["arguments"] = new JsonObject(), ["_meta"] = meta }
        };
        var answer = await from(HttpMethod.Post, url, new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {credential}",
            ["Content-Type"] = "application/json",
            ["Accept"] = "application/json, text/event-stream",
            ["MCP-Protocol-Version"] = ProtocolVersion,
            ["Mcp-Method"] = "tools/call",
            ["Mcp-Name"] = "fs_info"
        }, call.ToJsonString());
        return $"{(int)answer.Status} {answer.Body}";
    }
}
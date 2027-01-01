using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Tools.FileSystem;
using Domain.Tools.FileSystem.Bridge;
using global::Agent.App;
using Infrastructure.Agents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Unit.Deployment;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Unit.Agent;

// The bridge over HTTP: one request per kernel operation, the call token as the only credential.
// What each operation means is VfsCall's and is asserted at the exec tool's seam; this pins the
// wire — the token gate, the answer shapes the daemon parses, and that the public proxy never
// reaches it.
public class VfsBridgeApiTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly VfsBridge _bridge;

    public VfsBridgeApiTests()
    {
        _bridge = new VfsBridge(_time, new VfsBridgeSettings { MaxFileBytes = 1024 });
    }

    private VfsCall Mint(ToolPermission? permission = null) => _bridge.Mint(
        BridgeFixtures.Registry((new MemoryDisk("vault", new Dictionary<string, string>
        {
            ["notes/a.md"] = "alpha\n"
        }), "/vault", null)),
        permission ?? BridgeFixtures.Everything, null, null);

    public static TheoryData<string> Operations => ["attr", "list", "walk", "read", "write", "mkdir", "delete"];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task AnOperationWithNoTokenOrAnUnknownOne_IsUnauthorized(string op)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var none = await client.PostAsync($"/api/vfs-bridge/{op}?path=/vault", null);
        using var unknown = await client.SendAsync(Request(op, "/vault", "not-a-token"));

        none.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        unknown.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // What comes over a tunnel may stop partway for as long as the tunnel is paused, and is taken however
    // slowly it comes. That is only for a request whose call token is good: anyone else's is held to the
    // server's own pace, and so is every other route.
    [Theory]
    [InlineData("write?path=/vault/a.md&new=true", true, true)]
    [InlineData("action?path=/vault/a.md", true, true)]
    [InlineData("write?path=/vault/a.md&new=true", false, false)]
    [InlineData("action?path=/vault/a.md", false, false)]
    [InlineData(null, true, false)]
    public async Task OnlyABridgeRequestWithALiveToken_MayComeHoweverSlowly(string? operation, bool live, bool slowly)
    {
        var rate = new BodyDataRate();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IVfsBridge>(_bridge);
        await using var app = builder.Build();
        app.Use((http, next) =>
        {
            http.Features.Set<IHttpMinRequestBodyDataRateFeature>(rate);
            return next();
        });
        app.MapVfsBridge();
        app.MapPost("/elsewhere", () => "ok");
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, operation is null ? "/elsewhere" : $"/api/vfs-bridge/{operation}")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new("Bearer", live ? Mint().Token : "not-a-token");

        using var response = await client.SendAsync(request);

        (rate.MinDataRate is null).ShouldBe(slowly);
        response.StatusCode.ShouldNotBe(HttpStatusCode.InternalServerError);
    }

    // Held to nothing until the token is known to be good, so its body is not read before that.
    [Fact]
    public async Task AnActionThatIsNotOne_IsABadRequest()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var request = Request("action", "/vault/notes/a.md", Mint().Token);
        request.Content = new StringContent("{ not json", Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private sealed class BodyDataRate : IHttpMinRequestBodyDataRateFeature
    {
        public MinDataRate? MinDataRate { get; set; } = new(240, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ACompletedToken_IsUnauthorized()
    {
        var call = Mint();
        _bridge.Complete(call.Token);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Request("read", "/vault/notes/a.md", call.Token));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // A token whose exec never returned is reclaimed once it outlives any timeout a sandbox accepts.
    [Fact]
    public async Task AnExpiredToken_IsUnauthorized()
    {
        var call = Mint();
        _time.Advance(VfsBridge.Lifetime + TimeSpan.FromSeconds(1));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Request("read", "/vault/notes/a.md", call.Token));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task AnAttr_AnswersKindAndSize()
    {
        var call = Mint();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Request("attr", "/vault/notes/a.md", call.Token));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["kind"]!.GetValue<string>().ShouldBe("file");
        body["size"]!.GetValue<long>().ShouldBe(6);
    }

    [Fact]
    public async Task AListing_AnswersEntriesWithTheirKinds()
    {
        var call = Mint();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Request("list", "/vault", call.Token));

        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["entries"]!.AsArray().Select(e => (e!["name"]!.GetValue<string>(), e["kind"]!.GetValue<string>()))
            .ShouldBe([("notes", "dir")]);
        body["truncated"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task AWalk_AnswersTheStepsAndTheListing()
    {
        var call = Mint();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Request("walk", "/vault/notes", call.Token));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["steps"]!.AsArray().Select(s => (s!["path"]!.GetValue<string>(), s["kind"]!.GetValue<string>()))
            .ShouldBe([("/vault", "dir"), ("/vault/notes", "dir")]);
        body["listing"]!["entries"]!.AsArray().Select(e => (e!["name"]!.GetValue<string>(), e["kind"]!.GetValue<string>()))
            .ShouldBe([("a.md", "file")]);
    }

    [Fact]
    public async Task ARead_AnswersTheBytes()
    {
        var call = Mint();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Request("read", "/vault/notes/a.md", call.Token));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync()).ShouldBe("alpha\n");
    }

    [Fact]
    public async Task AWrite_TakesTheWholeFileAsTheBody()
    {
        var call = Mint();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/vfs-bridge/write?path=%2Fvault%2Fnotes%2Fb.md&new=true")
        {
            Content = new ByteArrayContent("beta\n"u8.ToArray())
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", call.Token);

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var change = call.Changes.ShouldHaveSingleItem();
        (change.Path, change.Operation, change.Status).ShouldBe(("/vault/notes/b.md", "create", "applied"));
    }

    [Fact]
    public async Task ARevocation_MarksTheCallRevoked()
    {
        var call = Mint();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/vfs-bridge/revoke");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", call.Token);

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        call.Revoked.ShouldBeTrue();
    }

    // A refusal carries the errno the daemon hands the kernel and the mount's own envelope.
    [Fact]
    public async Task ARefusal_AnswersItsErrnoAndTheEnvelope()
    {
        var call = Mint(ToolPermission.None);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Request("read", "/vault/notes/a.md", call.Token));

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["errno"]!.GetValue<string>().ShouldBe("EACCES");
        body["error"]!["errorCode"]!.GetValue<string>().ShouldBe("permission_denied");
    }

    // The bridge answers sandbox commands on the deployment's own network; the public proxy routes
    // /api/agents* to the agent and must never route this.
    [Fact]
    public void ThePublicProxy_DoesNotRouteTheBridge()
    {
        var agentRoutes = DeploymentFiles.Caddyfile().Hosts
            .SelectMany(h => h.Routes)
            .Where(r => r.Upstream?.StartsWith("agent:", StringComparison.Ordinal) == true)
            .ToList();

        agentRoutes.ShouldNotBeEmpty("the proxy routes the registration API to the agent, so this proves something");
        agentRoutes.ShouldAllBe(r => r.Matcher != null, "a catch-all to the agent would route it");
        agentRoutes.ShouldAllBe(r => !VfsBridgeApi.Route.StartsWith(r.Matcher!.TrimEnd('*'), StringComparison.Ordinal));
    }

    // Two numbers on this side are only right while they stand in order with one kept elsewhere,
    // and nothing else would say so when one of them moved: a token must outlast the longest
    // command the sandbox accepts, or a long command's last writes arrive unauthorized; and the
    // ceiling is the policy only while it sits below what the daemon refuses to hold.
    [Fact]
    public void ATokensBackstop_OutlastsTheLongestCommandTheSandboxAccepts()
    {
        var sandbox = JsonNode.Parse(File.ReadAllText(
            Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerSandbox", "appsettings.json")))!;

        VfsBridge.Lifetime.ShouldBeGreaterThan(TimeSpan.FromSeconds(sandbox["MaxTimeoutSeconds"]!.GetValue<int>()));
    }

    [Fact]
    public void TheShippedCeiling_SitsBelowWhatTheDaemonWillHold()
    {
        var root = TestHelpers.FindSolutionRoot();
        var agent = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "Agent", "appsettings.json")))!;
        var daemon = File.ReadAllText(Path.Combine(root, "sandbox-runtime", "src", "vfs", "bridge.rs"));
        var held = Regex.Match(daemon, @"pub const MAX_FILE: u64 = 1 << (?<shift>\d+);");

        held.Success.ShouldBeTrue("the daemon's bound is read from its source, so this proves something");
        agent["vfsBridge"]!["maxFileBytes"]!.GetValue<long>().ShouldBeLessThan(1L << int.Parse(held.Groups["shift"].Value));
    }

    // A body past the call's ceiling is refused as too large, whatever length it claimed: the
    // endpoint stops reading at the ceiling rather than buffer what it is about to refuse.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteBodyPastTheCeiling_IsRefusedAsTooLarge(bool declaresItsLength)
    {
        var call = Mint();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = Request("write", "/vault/notes/a.md", call.Token);
        var body = new byte[4096];
        request.Content = declaresItsLength ? new ByteArrayContent(body) : new StreamContent(new MemoryStream(body));

        using var response = await client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["errno"]!.GetValue<string>().ShouldBe(Errnos.TooLarge);
    }

    private static HttpRequestMessage Request(string op, string path, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/vfs-bridge/{op}?path={Uri.EscapeDataString(path)}");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IVfsBridge>(_bridge);

        var app = builder.Build();
        app.MapVfsBridge();
        await app.StartAsync();
        return app;
    }
}
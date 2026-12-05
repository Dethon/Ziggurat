using System.Net;
using Domain.DTOs.Channel;
using Domain.Security;
using McpServerSugary.Channel;
using Shouldly;

namespace Tests.Smoke;

public sealed partial class StackSmokeTests
{
    [SkippableFact]
    public async Task ASignedOutPage_IsSentToSignInAndBack()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var response = await SendAsync(HttpMethod.Get, stack.MainHost, "/", accept: "text/html");

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldStartWith($"https://{stack.MainHost}/accounts/sign-in?returnUrl=");
    }

    // A phone holding a worker from before sign-in has no other way to the sign-in page than these
    // signed-out fetches.
    [SkippableFact]
    public async Task AnInstalledAppsFiles_AreServedSignedOut_ButNotItsPagesOrItsApi()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        foreach (var (host, worker, api) in new[]
                 {
                     (stack.MainHost, "/service-worker.js", "/api/config"), (stack.SugaryHost, "/sw.js", "/api/meals"),
                     (stack.DashboardHost, "/service-worker.js", "/api/metrics/summary")
                 })
        {
            var script = stack.Request(HttpMethod.Get, host, worker);
            script.Headers.Add("Sec-Fetch-Mode", "same-origin");
            script.Headers.Add("Sec-Fetch-Dest", "serviceworker");
            (await stack.Http.SendAsync(script)).StatusCode.ShouldBe(HttpStatusCode.OK, $"{host}{worker}");

            var page = stack.Request(HttpMethod.Get, host, "/");
            page.Headers.Add("Sec-Fetch-Mode", "navigate");
            page.Headers.Add("Accept", "text/html");
            (await stack.Http.SendAsync(page)).StatusCode.ShouldBe(HttpStatusCode.Redirect, $"{host}/");

            (await SendAsync(HttpMethod.Get, host, api)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{host}{api}");
        }
    }

    [SkippableFact]
    public async Task AnIdentityHeaderTheBrowserSends_IsNotBelieved()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var request = stack.Request(HttpMethod.Get, stack.MainHost, "/");
        request.Headers.Add("Accept", "text/html");
        request.Headers.Add("X-Ziggurat-User", SomebodyElse);
        request.Headers.Add("X-Ziggurat-Roles", "owner,operator");

        (await stack.Http.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    [SkippableFact]
    public async Task TheChatClient_AndItsHub_AdmitASignedInPerson()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        (await SendAsync(HttpMethod.Get, stack.MainHost, "/", stack.MemberSession, "text/html")).StatusCode
            .ShouldBe(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Post, stack.MainHost, "/hubs/chat/negotiate?negotiateVersion=1")).StatusCode
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await SendAsync(HttpMethod.Post, stack.MainHost, "/hubs/chat/negotiate?negotiateVersion=1", stack.MemberSession))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [SkippableFact]
    public async Task TheAccountsInternalApi_IsNotReachableThroughTheProxy()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        // The dashboard routes no accounts path, and its session check refuses a signed-out request first.
        var answers = await Task.WhenAll(stack.Hosts.Select(async host =>
            (host, (await SendAsync(HttpMethod.Post, host, "/accounts/internal/resolve")).StatusCode)));

        answers.ShouldAllBe(a => a.host == stack.DashboardHost
            ? a.StatusCode == HttpStatusCode.Unauthorized
            : a.StatusCode == HttpStatusCode.NotFound);
    }

    [SkippableFact]
    public async Task TheDashboard_AdmitsTheOperatorAlone()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        (await SendAsync(HttpMethod.Get, stack.DashboardHost, "/", stack.MemberSession, "text/html")).StatusCode
            .ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Get, stack.DashboardHost, "/", stack.OperatorSession, "text/html")).StatusCode
            .ShouldBe(HttpStatusCode.OK);
    }

    [SkippableFact]
    public async Task Sugary_AnswersOnlyASignedInPerson_AndNeverItsMcpOutside()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        (await SendAsync(HttpMethod.Get, stack.SugaryHost, "/api/meals")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await SendAsync(HttpMethod.Get, stack.SugaryHost, "/api/meals", stack.MemberSession)).StatusCode
            .ShouldBe(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Get, stack.SugaryHost, "/mcp")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [SkippableFact]
    public async Task OnlyTheProxy_IsPublishedPastLoopback()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        // The kit's too: a tunnelled server needs no port, and the kit's Redis is on loopback.
        var ports = await Task.WhenAll(new[] { "jackbot-smoke", SmokeStack.KitProject }.Select(project =>
            SmokeStack.DockerAsync("ps", "--filter", $"label=com.docker.compose.project={project}",
                "--format", "{{.Names}} {{.Ports}}")));

        ports.SelectMany(p => p.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            .Where(line => line.Contains("0.0.0.0:", StringComparison.Ordinal) && !line.StartsWith("caddy ", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    [SkippableFact]
    public async Task Redis_RefusesAWrongPassword()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var answer = await SmokeStack.DockerAsync("exec", "-e", "REDISCLI_AUTH=", "redis", "redis-cli", "-a", "not-it",
            "--no-auth-warning", "ping");

        // redis-cli reports the refused AUTH on stderr; what the ping itself gets back is NOAUTH.
        answer.ShouldContain("NOAUTH");
        answer.ShouldNotContain("PONG");
    }

    // Anything on the compose network can skip Caddy, so the apps must believe the signed assertion alone.
    [SkippableFact]
    public async Task TheAppsBehindTheProxy_BelieveNoIdentityTheAccountsServiceDidNotSign()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        var plain = new Dictionary<string, string>
        {
            ["X-Ziggurat-User"] = SomebodyElse,
            ["X-Ziggurat-Tenant"] = SomebodyElse,
            ["X-Ziggurat-Roles"] = "owner,operator"
        };
        var forged = new Dictionary<string, string>(plain)
        {
            ["X-Ziggurat-Assertion"] = TestAssertions.Of(new Account(SomebodyElse, SomebodyElse), SugaryChannel.ChannelId, ["owner", "operator"])
        };
        var agentApi = new Dictionary<string, string>(plain) { ["Authorization"] = $"Bearer {await AgentApiSecretAsync()}" };

        (await SmokeStack.FromInsideAsync(HttpMethod.Get, "http://mcp-sugary:8080/api/meals", plain)).Status
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await SmokeStack.FromInsideAsync(HttpMethod.Get, "http://mcp-sugary:8080/api/meals", forged)).Status
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await SmokeStack.FromInsideAsync(HttpMethod.Get, "http://observability:8080/", plain)).Status
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await SmokeStack.FromInsideAsync(HttpMethod.Get, "http://agent:8080/api/agents", agentApi)).Status
            .ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SkippableFact]
    public async Task SugaryAndTheDashboard_AreSignedOutForPlainIdentityHeaders()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        foreach (var (host, path) in new[] { (stack.SugaryHost, "/api/meals"), (stack.DashboardHost, "/") })
        {
            var request = stack.Request(HttpMethod.Get, host, path);
            request.Headers.Add("X-Ziggurat-User", SomebodyElse);
            request.Headers.Add("X-Ziggurat-Tenant", SomebodyElse);
            request.Headers.Add("X-Ziggurat-Roles", "owner,operator");

            (await stack.Http.SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, host);
        }
    }

    [SkippableFact]
    public async Task AnAssertion_OpensTheAppItWasSignedFor_AndNoOther()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        // The member, whom the stack makes with Sugary on; the operator's link makes them without it.
        var forSugary = await AssertionAsync(stack.MemberSession, SugaryChannel.ChannelId);
        var forDashboard = await AssertionAsync(stack.OperatorSession, AppChannels.Dashboard);
        var forSexyTime = await AssertionAsync(stack.OperatorSession, AppChannels.SexyTime);
        var agentSecret = await AgentApiSecretAsync();

        (await AsAsync("http://mcp-sugary:8080/api/meals", forSugary)).ShouldBe(HttpStatusCode.OK);
        (await AsAsync("http://observability:8080/", forDashboard)).ShouldBe(HttpStatusCode.OK);
        (await AsAsync("http://agent:8080/api/agents", forSexyTime, agentSecret)).ShouldBe(HttpStatusCode.OK);
        (await AsAsync("http://observability:8080/", forSugary)).ShouldBe(HttpStatusCode.Unauthorized);
        (await AsAsync("http://mcp-sugary:8080/api/meals", forDashboard)).ShouldBe(HttpStatusCode.Unauthorized);
        (await AsAsync("http://agent:8080/api/agents", forSugary, agentSecret)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [SkippableFact]
    public async Task TheSigningKeys_ArePublishedInside_AndNeverThroughTheProxy()
    {
        Skip.IfNot(SmokeStack.IsEnabled, "no smoke stack");

        (await SmokeStack.FromInsideAsync(HttpMethod.Get, "http://accounts:8080/accounts/internal/jwks")).Body.ShouldContain("\"kty\"");
        (await SmokeStack.FromInsideAsync(HttpMethod.Get, "http://agent:8080/internal/jwks")).Body.ShouldContain("\"kty\"");

        var answers = await Task.WhenAll(stack.Hosts.SelectMany(host => new[] { "/accounts/internal/jwks", "/internal/jwks" }
            .Select(async path => (host, path,
                body: await (await SendAsync(HttpMethod.Get, host, path, stack.OperatorSession)).Content.ReadAsStringAsync()))));

        answers.Where(a => a.body.Contains("\"kty\"", StringComparison.Ordinal)).Select(a => $"{a.host}{a.path}").ShouldBeEmpty();
    }

    private static async Task<string> AgentApiSecretAsync() =>
        (await SmokeStack.DockerAsync("exec", "agent", "printenv", "AGENTAPI__SHAREDSECRET")).Trim();

    // The assertion the session check signs for a session on one channel, asked for as Caddy asks.
    private static async Task<string> AssertionAsync(string session, string channel) =>
        (await SmokeStack.FromInsideAsync(HttpMethod.Get, $"http://accounts:8080/accounts/verify?channel={channel}",
            new Dictionary<string, string> { ["Cookie"] = $"ziggurat_session={session}" }))
        .Headers[ForwardedAccount.AssertionHeader];

    private static async Task<HttpStatusCode> AsAsync(string url, string assertion, string? secret = null)
    {
        var headers = new Dictionary<string, string> { [ForwardedAccount.AssertionHeader] = assertion };
        if (secret is not null)
        {
            headers["Authorization"] = $"Bearer {secret}";
        }

        return (await SmokeStack.FromInsideAsync(HttpMethod.Get, url, headers)).Status;
    }
}
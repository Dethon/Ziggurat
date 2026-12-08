using System.Text.RegularExpressions;
using Domain.DTOs.Admin;
using Domain.DTOs.Channel;
using Domain.Security;
using McpServerSugary.Channel;
using Shouldly;

namespace Tests.Unit.Deployment;

public partial class DeploymentConformanceTests
{
    // The check answers whoever holds the cookie with a signed assertion, for any channel, the admin
    // API's included; forward_auth asks it on the compose network, so a same-origin script must never
    // reach it to read an assertion out of its answer.
    [Fact]
    public void TheSessionCheck_IsAnswered404OnEveryHostThatRoutesTheAccountsService()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts
            .Where(h => h.Routes.Any(r => r.Matcher == "/accounts/*" && r.Upstream == "accounts:8080"))
            .ToList();

        hosts.ShouldNotBeEmpty();
        foreach (var host in hosts)
        {
            var routes = host.Routes.ToList();
            var refusal = routes.FindIndex(r => r.Matcher == "/accounts/verify*");
            refusal.ShouldBeGreaterThanOrEqualTo(0, $"{host.Name} refuses the session check");
            routes[refusal].Upstream.ShouldBeNull();
            routes[refusal].Body.ShouldContain("respond 404");
            refusal.ShouldBeLessThan(routes.FindIndex(r => r.Upstream == "accounts:8080"), host.Name);
            foreach (var path in new[] { "/accounts/verify", $"/accounts/verify?channel={AppChannels.Admin}" })
            {
                RouteFor(host, path)!.Matcher.ShouldBe("/accounts/verify*", $"{host.Name} {path}");
            }
        }

        DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('('))
            .ShouldAllBe(h => RouteFor(h, "/accounts/verify")!.Upstream != "accounts:8080");
    }

    // Memory text and usage per person are the operator's alone.
    [Fact]
    public void TheDashboard_AdmitsOnlyTheOperatorsSession()
    {
        var host = DeploymentFiles.Caddyfile().Host(DashboardHost);

        host.ForwardAuth.ShouldNotBeNull();
        host.ForwardAuth.Upstream.ShouldBe("accounts:8080");
        host.ForwardAuth.Uri.ShouldBe($"/accounts/verify?role=operator&channel={AppChannels.Dashboard}");
        host.ForwardAuth.CopiedHeaders.ShouldBe(ForwardedAccount.Headers, ignoreOrder: true);
        // Not in front of the client's own files fetched by anything but a page being opened, which an
        // installed dashboard updates itself with signed out (its gate serves only files of its web root).
        host.ForwardAuth.Matcher.ShouldBe("@checked");
        var checkedBody = Regex.Match(host.Body, @"@checked \{\s*not \{(?<conditions>[^}]*)\}\s*\}").Groups["conditions"].Value
            .Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        checkedBody.ShouldBe(
            ["not header Sec-Fetch-Mode navigate", "not header Accept *text/html*", "not path /api/* /hubs/* /accounts/*"],
            ignoreOrder: true);
        host.Routes.ShouldNotBeEmpty();
        host.Routes.Where(r => r.Matcher is not ($"{AdminProtocol.Operator}/*" or "/accounts/internal/*"))
            .ShouldAllBe(r => r.Upstream == "observability:8080");
        var admin = host.Routes.Single(r => r.Matcher == $"{AdminProtocol.Operator}/*");
        admin.Upstream.ShouldBe("accounts:8080");
        admin.ForwardAuth.ShouldNotBeNull().Uri.ShouldBe($"/accounts/verify?channel={AppChannels.Admin}");
    }

    // Each route believes the person the proxy hands it. Each check names the channel the route's
    // turns come on, which the signed assertion then names; the agent refuses a turn whose assertion
    // names another.
    [Theory]
    [InlineData(MainHost, null, ChannelIds.SignalR)]
    [InlineData(MainHost, "/hubs/*", ChannelIds.SignalR)]
    [InlineData(MainHost, "/api/attachments*", ChannelIds.SignalR)]
    [InlineData(MainHost, "/api/dictation*", ChannelIds.SignalR)]
    [InlineData(MainHost, "/api/voice-mode/*", ChannelIds.SignalR)]
    [InlineData(SexyHost, null, AppChannels.SexyTime)]
    [InlineData(SexyHost, "/hubs/*", ChannelIds.SignalR)]
    [InlineData(SexyHost, "/api/attachments*", ChannelIds.SignalR)]
    [InlineData(SexyHost, "/api/dictation*", ChannelIds.SignalR)]
    [InlineData(SugaryHost, null, SugaryChannel.ChannelId)]
    [InlineData(MainHost, "/accounts/admin/*", AppChannels.Admin)]
    public void TheChatClientsRoutes_GoThroughTheSessionCheckAndCopyItsHeaders(string hostName, string? matcher, string channel)
    {
        var route = DeploymentFiles.Caddyfile().Host(hostName).Routes.Single(r => r.Matcher == matcher);

        var check = route.ForwardAuth.ShouldNotBeNull($"{hostName} {matcher ?? "(catch-all)"} is not checked");
        check.Upstream.ShouldBe("accounts:8080");
        check.Uri.ShouldBe($"/accounts/verify?channel={channel}");
        check.CopiedHeaders.ShouldBe(ForwardedAccount.Headers, ignoreOrder: true);
    }

    // An installed app fetches its new service worker and shell files signed out too, which is how a
    // phone holding a worker from before sign-in gets one that lets the sign-in page through.
    [Theory]
    [InlineData(MainHost, "webui:8080")]
    [InlineData(SugaryHost, "mcp-sugary:8080")]
    [InlineData(SexyHost, "sexytime:8080")]
    public void TheAppsOwnFiles_AreServedSignedOut_ButNoNavigationAndNoApi(string hostName, string app)
    {
        var host = DeploymentFiles.Caddyfile().Host(hostName);

        var shell = host.Routes.Single(r => r.Matcher == "@shell");
        shell.Upstream.ShouldBe(app);
        shell.ForwardAuth.ShouldBeNull();
        var matcher = Regex.Match(host.Body, @"@shell \{(?<conditions>[^}]*)\}").Groups["conditions"].Value
            .Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        matcher.ShouldBe(["not header Sec-Fetch-Mode navigate", "not header Accept *text/html*", "not path /api/*"], ignoreOrder: true);
        host.Routes.Single(r => r.Matcher == null).ForwardAuth.ShouldNotBeNull();
    }

    // The check refuses a request that names no channel.
    [Fact]
    public void EverySessionCheck_NamesWhatItGuardsAndCopiesEveryHeader()
    {
        var checks = DeploymentFiles.Caddyfile().Hosts
            .SelectMany(h => h.Routes.Select(r => r.ForwardAuth).Append(h.ForwardAuth).OfType<CaddyForwardAuth>()
                .Select(check => (h.Name, Check: check)))
            .ToList();

        checks.ShouldNotBeEmpty();
        checks.ShouldAllBe(c => c.Check.CopiedHeaders.Order().SequenceEqual(ForwardedAccount.Headers.Order()));
        checks.ShouldAllBe(c => c.Check.Uri != null && c.Check.Uri.Contains("channel="));
    }

    // A home screen widget can send no cookie, so its address carries its token (WidgetAccess).
    [Fact]
    public void SugarysWidget_IsRoutedWithoutTheSessionCheck_OnAHostThatLogsNoAddresses()
    {
        var host = DeploymentFiles.Caddyfile().Host(SugaryHost);

        var widget = host.Routes.Single(r => r.Matcher == "/widget/*");
        widget.Upstream.ShouldBe("mcp-sugary:8080");
        widget.ForwardAuth.ShouldBeNull();
        host.Body.Split('\n').Select(l => l.Trim())
            .ShouldNotContain(l => l == "log" || l.StartsWith("log ", StringComparison.Ordinal));
    }

    // The admin API believes only the assertion signed for the admin channel: reached on the main host,
    // and the operator's routes on the dashboard's, and on no host past that check.
    [Fact]
    public void TheAdminApi_IsReachedThroughItsSessionCheckAlone()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();

        foreach (var (hostName, path) in new[] { (MainHost, AdminProtocol.Settings), (DashboardHost, AdminProtocol.Households) })
        {
            var reached = RouteFor(DeploymentFiles.Caddyfile().Host(hostName), path).ShouldNotBeNull(hostName);
            reached.Upstream.ShouldBe("accounts:8080", hostName);
            reached.ForwardAuth.ShouldNotBeNull(hostName).Uri.ShouldBe($"/accounts/verify?channel={AppChannels.Admin}");
        }

        RouteFor(DeploymentFiles.Caddyfile().Host(DashboardHost), AdminProtocol.Settings)!.Upstream
            .ShouldNotBe("accounts:8080", "the owners' routes are the chat client's");
        foreach (var host in hosts)
        {
            foreach (var path in new[] { AdminProtocol.Settings, AdminProtocol.AllChanges, AdminProtocol.Households })
            {
                var route = RouteFor(host, path).ShouldNotBeNull($"{host.Name} {path}");
                if (route.Upstream == "accounts:8080")
                {
                    route.ForwardAuth.ShouldNotBeNull($"{host.Name} {path}").Uri.ShouldBe(
                        $"/accounts/verify?channel={AppChannels.Admin}", $"{host.Name} {path}");
                }
            }
        }
    }

    // Sign-in is how a signed-out person gets a session at all; the browse pages keep their own
    // link-claimed cookies so a Telegram or voice person can open them; SexyTime's server presents a
    // secret of its own.
    [Theory]
    [InlineData(MainHost, "/accounts/*")]
    [InlineData(MainHost, "/browse/*")]
    [InlineData(MainHost, "/api/agents*")]
    [InlineData(SexyHost, "/accounts/*")]
    [InlineData(SexyHost, "/api/agents*")]
    [InlineData(SugaryHost, "/accounts/*")]
    public void TheRoutesThatCarryTheirOwnCredential_DoNotAskTheSessionCheck(string hostName, string matcher)
    {
        var route = DeploymentFiles.Caddyfile().Host(hostName).Routes.Single(r => r.Matcher == matcher);

        route.ForwardAuth.ShouldBeNull();
    }

    // Sugary's /mcp is the deployment's, and a person's phone never needs it.
    [Fact]
    public void SugarysMcp_IsNotReachableThroughTheProxy()
    {
        var routes = DeploymentFiles.Caddyfile().Host(SugaryHost).Routes.ToList();

        var refusal = routes.FindIndex(r => r.Matcher == "/mcp*");
        refusal.ShouldBeGreaterThanOrEqualTo(0);
        routes[refusal].Upstream.ShouldBeNull();
        routes[refusal].Body.ShouldContain("respond 404");
        refusal.ShouldBeLessThan(routes.FindIndex(r => r.Matcher is null));
    }

    [Fact]
    public void Sugary_IsGivenNoAccessCode()
    {
        DeploymentFiles.Compose().Service("mcp-sugary").Environment.Keys
            .ShouldNotContain(key => key.StartsWith("SUGARYAPP__", StringComparison.Ordinal));
        DeploymentFiles.Placeholders().Keys
            .ShouldNotContain(key => key.StartsWith("SUGARYAPP__", StringComparison.Ordinal));
    }
}
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.Deployment;

// What the deployment files promise about the network and its secrets, checked where the operator
// ships them: a service handed more than it reads, or published past the proxy, fails here before it
// reaches a host.
//   DeploymentConformanceTests.cs                   certificates, build context, shipped keys, shared helpers
//   DeploymentConformanceTests.PortsAndSecrets.cs   what is published, and which service holds which secret
//   DeploymentConformanceTests.HouseholdServers.cs  tunnels, the relay, and what left for the tenant kit
//   DeploymentConformanceTests.Agent.cs             the agent's credentials and keys
//   DeploymentConformanceTests.Accounts.cs          the accounts service, its callers and the household migration
//   DeploymentConformanceTests.SessionCheck.cs      which routes the proxy checks the session on
//   DeploymentConformanceTests.Apps.cs              the apps server, its domain and its timings
//   DeploymentConformanceTests.AppsSandboxes.cs     the apps runner and the checks' browser
public partial class DeploymentConformanceTests
{
    private const string MainHost = "assistants.herfluffness.com";
    private const string SexyHost = "sexy.herfluffness.com";
    private const string SugaryHost = "sugary.herfluffness.com";
    private const string DashboardHost = "assistants-dashboard.herfluffness.com";

    // A local stack swaps the issuer by CADDY_TLS; the deployment never sets it, so every host must
    // fall back to the Cloudflare challenge rather than to the local CA a phone would not trust.
    [Fact]
    public void EveryHost_TakesTheDeploymentsCertificateUnlessToldOtherwise()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();

        hosts.ShouldNotBeEmpty();
        hosts.ShouldAllBe(h => h.Body.Contains("import tls_{$CADDY_TLS:cloudflare}"));
        DeploymentFiles.Compose().Service("caddy").Environment.ShouldNotContainKey("CADDY_TLS");
    }

    // A deploy renames a new Caddyfile over the old (rsync, git), which a bind mount of the file never
    // sees: prod reloaded stale routes for eleven days.
    [Fact]
    public void Caddy_MountsItsConfigurationFolder_NotTheFile()
    {
        var volumes = DeploymentFiles.Compose().Service("caddy").Volumes;

        volumes.ShouldContain("./caddy:/etc/caddy:ro");
        volumes.ShouldNotContain(v => v.Contains("/etc/caddy/Caddyfile", StringComparison.Ordinal));
    }

    // The prompts are markdown embedded into Domain, and the build context drops markdown: without
    // them an image's agents have no prompt.
    [Fact]
    public void ThePromptDocuments_ReachEveryImagesBuildContext()
    {
        var root = TestHelpers.FindSolutionRoot();
        var ignore = DeploymentFiles.DockerIgnore();
        var documents = Directory
            .EnumerateFiles(Path.Combine(root, "Domain", "Prompts"), "*.md", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .ToList();

        documents.ShouldNotBeEmpty();
        documents.ShouldAllBe(document => !ignore.Excludes(document));
    }

    [Fact]
    public void TheDebugOverride_PublishesOnLoopbackOnly()
    {
        var ports = DeploymentFiles.Compose("docker-compose.override.ports.yml").Services.Values
            .SelectMany(s => s.Ports)
            .ToList();

        ports.ShouldNotBeEmpty();
        ports.ShouldAllBe(p => p.BindAddress == "127.0.0.1");
    }

    // Looked for by the key and by its key id, through line breaks, so a key pasted as wrapped PEM is
    // found as well.
    [Fact]
    public void TheTestSigningKeys_AreNeverShipped()
    {
        var needles = TestSigningKeys.All
            .SelectMany(key => new[] { key, TestSigningKeys.Store(key).CurrentKeyId })
            .ToList();

        DeploymentFiles.Shipped()
            .Where(file =>
            {
                var text = string.Concat(File.ReadAllText(file).Replace("\\n", "").Where(c => !char.IsWhiteSpace(c)));
                return needles.Any(needle => text.Contains(needle, StringComparison.Ordinal));
            })
            .ShouldBeEmpty("a test signing key in a shipped file is a key every reader of the repository holds");
    }

    // The handle a request path lands on, as Caddy sorts handle blocks: the most specific path
    // matcher that matches it, else the catch-all.
    private static CaddyRoute? RouteFor(CaddyHost host, string path) =>
        host.Routes
            .Where(r => r.Matcher is { } m && (m.EndsWith('*') ? path.StartsWith(m.TrimEnd('*'), StringComparison.Ordinal) : path == m))
            .OrderByDescending(r => r.Matcher!.Length)
            .FirstOrDefault()
        ?? host.Routes.SingleOrDefault(r => r.Matcher is null);

    private static System.Text.Json.JsonElement ShippedSetting(string project, params string[] path)
    {
        var file = Path.Combine(Tests.E2E.Fixtures.TestHelpers.FindSolutionRoot(), project, "appsettings.json");
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file),
            new System.Text.Json.JsonDocumentOptions
            {
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true
            });
        return path.Aggregate(document.RootElement, (element, name) => element.GetProperty(name)).Clone();
    }
}
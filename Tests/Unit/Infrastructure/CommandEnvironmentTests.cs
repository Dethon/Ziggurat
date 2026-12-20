using Infrastructure.Clients.Bash;
using Shouldly;
using Tests.E2E.Fixtures;
using Xunit;

namespace Tests.Unit.Infrastructure;

public class CommandEnvironmentTests
{
    // Every key the deployment's secrets file and the tenant kit's declare — the sandbox runs in the
    // kit, beside the household's own — read from the files themselves so a secret added there later
    // is covered without touching this test.
    private static IReadOnlyList<string> DeploymentSecretKeys() =>
    [
        .. new[] { "DockerCompose", "TenantKit" }
            .SelectMany(folder => File.ReadAllLines(Path.Combine(TestHelpers.FindSolutionRoot(), folder, ".env")))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#') && line.Contains('='))
            .Select(line => line.Split('=', 2)[0])
            .Distinct()
    ];

    [Fact]
    public void Minimal_FromAServerHoldingEverySecret_PassesNoneOfThem()
    {
        var keys = DeploymentSecretKeys();
        keys.ShouldNotBeEmpty();
        var server = keys.ToDictionary(k => k, k => $"secret-{k}");
        server["PATH"] = "/home/sandbox_user/.local/bin:/usr/bin:/bin";
        server["TZ"] = "Europe/Madrid";

        var environment = CommandEnvironment.Minimal("/workspace", "/home/sandbox_user", server.GetValueOrDefault);

        environment.Keys.Intersect(keys.Where(k => k is not ("TZ" or "PATH" or "HOME"))).ShouldBeEmpty();
        environment.Values.ShouldNotContain(v => v.StartsWith("secret-"));
    }

    [Fact]
    // The home is the conversation's own workspace, and what a command downloads to reuse — pip's
    // and uv's wheels, a speech model, npm's tarballs — is kept in the home every conversation
    // shares, so a household fetches it once. That home is told by name: ~ is the workspace, and a
    // tool the image ships (app-build) keeps what later conversations must find there.
    public void Minimal_KeepsHomePathTimezoneAndLocale_AndKeepsDownloadsWhereConversationsShareThem()
    {
        var server = new Dictionary<string, string>
        {
            ["HOME"] = "/root",
            ["PATH"] = "/home/sandbox_user/.local/bin:/usr/bin:/bin",
            ["TZ"] = "Europe/Madrid",
            ["LANG"] = "C.UTF-8",
            ["LC_ALL"] = "C.UTF-8",
            ["OPENROUTER__APIKEY"] = "sk-leak"
        };

        var environment = CommandEnvironment.Minimal("/workspace", "/home/sandbox_user", server.GetValueOrDefault);

        environment.ShouldBe(new Dictionary<string, string>
        {
            ["HOME"] = "/workspace",
            ["SHARED_HOME"] = "/home/sandbox_user",
            ["XDG_CACHE_HOME"] = "/home/sandbox_user/.cache",
            ["npm_config_cache"] = "/home/sandbox_user/.npm",
            ["PATH"] = "/home/sandbox_user/.local/bin:/usr/bin:/bin",
            ["TZ"] = "Europe/Madrid",
            ["LANG"] = "C.UTF-8",
            ["LC_ALL"] = "C.UTF-8"
        }, ignoreOrder: true);
    }

    // A server started with no PATH of its own still hands its commands one a login shell can
    // start from.
    [Fact]
    public void Minimal_WithNoPathOnTheServer_FallsBackToTheSystemPath()
    {
        var environment = CommandEnvironment.Minimal("/workspace", "/home/sandbox_user", _ => null);

        environment["PATH"].ShouldBe(CommandEnvironment.DefaultPath);
        environment.ShouldNotContainKey("TZ");
    }
}
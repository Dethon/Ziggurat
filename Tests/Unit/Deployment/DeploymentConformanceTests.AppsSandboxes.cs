using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.Deployment;

public partial class DeploymentConformanceTests
{
    // A background script is the agent's code, so it runs where nothing is to be had, with no scratch
    // space since no run's data is written. The container's memory bounds it, with no swap and more than
    // the heap limit, and its launcher is exempt from the OOM killer (AppsRunnerMemoryTests run it under
    // exactly these).
    [Fact]
    public void TheAppsRunner_HoldsNothing_IsBounded_AndSharesANetworkWithTheAppsServerAlone()
    {
        var compose = DeploymentFiles.Compose();
        var runner = compose.Service("apps-runner");

        runner.Environment.ShouldBeEmpty();
        runner.EnvFiles.ShouldBeEmpty();
        runner.Volumes.ShouldBeEmpty();
        runner.Tmpfs.ShouldBeEmpty();
        runner.Ports.ShouldBeEmpty();
        runner.Devices.ShouldBeEmpty();
        runner.CapAdd.ShouldBeEmpty();
        runner.CapDrop.ShouldBe(["ALL"]);
        runner.Privileged.ShouldBeFalse();
        runner.ReadOnly.ShouldBeTrue();
        runner.Init.ShouldBeTrue();
        runner.SecurityOpt.ShouldBe(["no-new-privileges:true"]);
        runner.NetworkMode.ShouldBeNull();
        runner.Networks.ShouldBe(["apps-runner"]);
        compose.InternalNetworks.ShouldContain("apps-runner");
        compose.Services.Values.Where(s => s.Networks.Contains("apps-runner")).Select(s => s.Name)
            .ShouldBe(["mcp-apps", "apps-runner"], ignoreOrder: true);

        // A script's 256 MB, and Deno's own 96 that the launcher keeps in memory.
        runner.MemoryLimit.ShouldBe((256L + 96) << 20);
        runner.LockedMemoryLimit.ShouldBe(128L << 20);
        runner.MemoryAndSwapLimit.ShouldBe(runner.MemoryLimit, "no swap");
        runner.PidsLimit.ShouldBe(4096);
        runner.OomScoreAdjustment.ShouldBe(-1000);
    }

    // Past the launcher's longest a script is stopped there, whatever the settings say.
    [Fact]
    public void TheAppsServer_RunsBackgroundScriptsOnTheRunner_WithinItsLongest()
    {
        var directory = Path.Combine(DeploymentFiles.Directory, "apps-runner");
        var launcher = File.ReadAllText(Path.Combine(directory, "launcher.mjs"));
        var port = Regex.Match(launcher, @"const PORT = (\d+);").Groups[1].Value;
        var longest = TimeSpan.FromMilliseconds(int.Parse(Regex.Match(launcher, @"const LONGEST = ([\d_]+);").Groups[1].Value.Replace("_", "")));
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(TestHelpers.FindSolutionRoot(), "McpServerApps", "appsettings.json")).Build()
            .GetSection("Background").Get<global::McpServerApps.Settings.AppBackgroundSettings>().ShouldNotBeNull();

        File.ReadAllText(Path.Combine(directory, "Dockerfile")).ShouldContain($"EXPOSE {port}");
        DeploymentFiles.Compose().Service("mcp-apps").Environment.GetValueOrDefault("BACKGROUND__RUNNER")
            .ShouldBe($"ws://apps-runner:{port}/");
        // A call the library lets through, in its line's few other fields, is one the launcher takes.
        Regex.Match(launcher, @"const MAX_LINE = 1024 \* 1024;").Success.ShouldBeTrue();
        global::McpServerApps.Background.ScriptLibrary.MaxArguments.ShouldBeLessThan(1024 * 1024 - 1024);
        shipped.Runner.ShouldBeEmpty("where it runs is the deployment's");
        shipped.Deadline.ShouldBeLessThanOrEqualTo(longest);
        shipped.Poll.ShouldBeLessThan(TimeSpan.FromMinutes(global::Domain.Apps.AppBackground.MinMinutes));
    }

    // What a process with no permissions can reach is that Deno's own doing, so it is one exact Deno.
    [Fact]
    public void TheAppsRunner_IsOneExactDeno_AndAScriptIsStartedWithNoPermission()
    {
        var directory = Path.Combine(DeploymentFiles.Directory, "apps-runner");
        var dockerfile = File.ReadAllText(Path.Combine(directory, "Dockerfile"));
        var launcher = File.ReadAllText(Path.Combine(directory, "launcher.mjs"));
        string[] fetchNothing = ["--no-prompt", "--no-remote", "--no-npm", "--no-config", "--no-lock"];

        dockerfile.ShouldMatch(@"(?m)^FROM denoland/deno:alpine-\d+\.\d+\.\d+@sha256:[0-9a-f]{64}$");
        dockerfile.ShouldContain("USER deno");
        Regex.Matches(dockerfile, "--allow-[a-z]+[^\"]*").Select(m => m.Value)
            .ShouldBe(
            [
                "--allow-net=0.0.0.0:8080", "--allow-run=/bin/sh",
                "--allow-ffi=/usr/local/lib/glibc/libc.so.6", "--allow-read=/usr/local/lib/glibc"
            ]);
        fetchNothing.ShouldAllBe(flag => dockerfile.Contains($"\"{flag}\""));
        var script = Regex.Match(launcher, @"const DENO = \[(?<args>.*?)\];", RegexOptions.Singleline).Groups["args"].Value;
        script.ShouldNotBeEmpty();
        fetchNothing.ShouldAllBe(flag => script.Contains($"\"{flag}\""));
        script.ShouldNotContain("--allow");
        launcher.ShouldContain("clearEnv: true");
    }

    // A check runs the agent's code in a browser, under Chromium's own sandbox: its syscall filter lets
    // through the user namespaces that needs, never `unconfined`. Of the host it has the GPU's render node
    // alone, for WebGL: the render group, not the card's.
    [Fact]
    public void TheChecksBrowser_HoldsNothingButTheRenderNode_AndSharesANetworkWithTheAppsServerAlone()
    {
        var compose = DeploymentFiles.Compose();
        var browser = compose.Service("apps-browser");

        browser.Environment.ShouldBeEmpty();
        browser.EnvFiles.ShouldBeEmpty();
        browser.Volumes.ShouldBeEmpty();
        browser.Ports.ShouldBeEmpty();
        browser.Devices.ShouldBe(["/dev/dri:/dev/dri"]);
        browser.GroupAdd.ShouldBe(["${RENDER_GID:-993}"]);
        browser.CapAdd.ShouldBeEmpty();
        browser.CapDrop.ShouldBe(["ALL"]);
        browser.Privileged.ShouldBeFalse();
        browser.SecurityOpt.ShouldBe(["no-new-privileges:true", "seccomp=${REPOSITORY_PATH}/DockerCompose/seccomp/ziggurat-apps-browser.json"]);
        File.Exists(Path.Combine(DeploymentFiles.Directory, "seccomp", "ziggurat-apps-browser.json")).ShouldBeTrue();
        browser.Networks.ShouldBe(["apps-browser"]);
        compose.Services.Values.Where(s => s.Networks.Contains("apps-browser")).Select(s => s.Name)
            .ShouldBe(["mcp-apps", "apps-browser"], ignoreOrder: true);
    }

    // The agent's code chooses where the check's page goes, and an origin it reaches can redirect it on, so
    // the browser's network is `internal` (not the LAN, the host's ports or the internet); the egress proxy
    // judges every address it dials (Checks/CheckEgress).
    [Fact]
    public void TheChecksBrowsersOnlyWayOut_IsTheAppsServersEgressProxy()
    {
        var compose = DeploymentFiles.Compose();
        var apps = compose.Service("mcp-apps").Environment;
        var egress = new global::McpServerApps.Settings.AppListeners().Egress;

        compose.Service("apps-browser").Networks.ShouldAllBe(network => compose.InternalNetworks.Contains(network));
        compose.Service("apps-browser").NetworkMode.ShouldBeNull();
        compose.Service("apps-browser").Networks.ShouldNotContain("default");
        apps.GetValueOrDefault("CHECKS__BROWSER__PROXY").ShouldBe($"mcp-apps:{egress}");
        compose.Service("mcp-apps").Networks.ShouldContain(network => !compose.InternalNetworks.Contains(network),
            "the apps server dials the internet for the browser");
    }

    // The flags that put WebGL on the GPU leave a page no WebGL at all where the browser has no render node
    // it can use, never the software fallback; so the apps server sends them where the browser has the node,
    // and every override that takes the node away turns them off. Chromium reaches the GPU through Mesa's
    // EGL, which bookworm's Mesa has for no GPU newer than it (the deployment's Radeon 890M is).
    [Theory]
    [InlineData("docker-compose.override.no-dri.yml")]
    [InlineData("docker-compose.override.nvidia.yml")]
    public void TheChecksBrowser_DrawsWebGlOnTheGpu_WhereItHasTheRenderNodeAlone(string taking)
    {
        DeploymentFiles.Compose().Service("mcp-apps").Environment.GetValueOrDefault("CHECKS__BROWSER__GPU").ShouldBe("true");
        BrowserDockerfile().ShouldMatch(@"-t bookworm-backports[^\n]*\blibegl-mesa0\b");

        var without = DeploymentFiles.Compose(taking);
        without.Services.Keys.ShouldContain("apps-browser");
        without.Service("apps-browser").Devices.ShouldBeEmpty();
        without.Service("mcp-apps").Environment.GetValueOrDefault("CHECKS__BROWSER__GPU").ShouldBe("false");
    }

    // 10080 is a port Chromium refuses to dial, so not even a renderer reaches the server.
    [Fact]
    public void TheAppsServer_RunsItsChecksOnTheChecksBrowser_ReachingItsPagesListenerByName()
    {
        var apps = DeploymentFiles.Compose().Service("mcp-apps").Environment;
        var port = Regex.Match(BrowserDockerfile(), @"""--port"",\s*""(\d+)""").Groups[1].Value;
        var pages = new global::McpServerApps.Settings.AppListeners().Pages;

        port.ShouldBe("10080");
        BrowserDockerfile().ShouldContain($"EXPOSE {port}");
        apps.GetValueOrDefault("CHECKS__BROWSER__ENDPOINT").ShouldBe($"ws://apps-browser:{port}/");
        apps.GetValueOrDefault("CHECKS__BROWSER__PAGES")
            .ShouldBe($"mcp-apps:{pages}");
    }

    // The apps server's image holds the credential, Redis and every household's repositories.
    [Fact]
    public void Chromium_IsInstalledInTheChecksBrowsersImageAlone()
    {
        var root = TestHelpers.FindSolutionRoot();
        var installing = DeploymentFiles.Compose().Services.Values
            .Where(s => s.Dockerfile is not null)
            .Where(s =>
            {
                var context = s.BuildContext == "${REPOSITORY_PATH}" ? root : Path.Combine(DeploymentFiles.Directory, s.BuildContext!);
                return File.ReadLines(Path.Combine(context, s.Dockerfile!))
                    .Where(line => !line.TrimStart().StartsWith('#'))
                    .Any(line => Regex.IsMatch(line, @"\bchromium\b|mcr\.microsoft\.com/playwright", RegexOptions.IgnoreCase));
            })
            .Select(s => s.Name)
            .ToList();

        installing.ShouldBe(["apps-browser"]);
    }

    // A Playwright client and server refuse each other unless their versions match.
    [Theory]
    [InlineData("apps-browser")]
    [InlineData("camoufox")]
    public void APlaywrightServersImage_PinsTheClientsPlaywright(string image)
    {
        var root = TestHelpers.FindSolutionRoot();
        var client = Regex.Match(File.ReadAllText(Path.Combine(root, "Infrastructure", "Infrastructure.csproj")),
            @"Include=""Microsoft\.Playwright"" Version=""([^""]+)""").Groups[1].Value;
        var dockerfile = File.ReadAllText(Path.Combine(DeploymentFiles.Directory, image, "Dockerfile"));

        client.ShouldNotBeNullOrEmpty();
        var pins = Regex.Matches(dockerfile, @"playwright(?:-core)?[@:]v?(\d+\.\d+\.\d+)").Select(m => m.Groups[1].Value).ToList();
        pins.ShouldNotBeEmpty();
        pins.ShouldAllBe(pin => pin == client);
    }

    // The driver's Node may need libraries the runtime image lacks (1.65's libatomic hung every browse in
    // production while the suite was green), so a bump that needs another one fails the build.
    [Theory]
    [InlineData("McpServerWebSearch")]
    [InlineData("McpServerApps")]
    public void AnImageThatStartsThePlaywrightDriver_RunsItWhenItIsBuilt(string project)
    {
        var dockerfile = File.ReadAllText(Path.Combine(TestHelpers.FindSolutionRoot(), project, "Dockerfile"));
        var final = dockerfile[dockerfile.LastIndexOf("\nFROM ", StringComparison.Ordinal)..];

        final.ShouldMatch(@"(?m)^(RUN| &&) \.playwright/node/\*/node \.playwright/package/cli\.js --version$");
    }

    private static string BrowserDockerfile() =>
        File.ReadAllText(Path.Combine(DeploymentFiles.Directory, "apps-browser", "Dockerfile"));
}
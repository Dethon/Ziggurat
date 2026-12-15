using System.Text.RegularExpressions;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.Infrastructure;

// The browser runs in the Camoufox sidecar, and the .NET client connects to it over Playwright's
// wire protocol, which refuses any client whose major.minor differs from the server's (428
// "Playwright version mismatch"). The client version is a NuGet reference and the server's is a
// pair of strings in a Dockerfile, so a routine dependency bump moves one and not the other, and
// every web_browse in production fails while web_search keeps working.
public partial class CamoufoxPlaywrightVersionTests
{
    [Fact]
    public void TheCamoufoxSidecar_RunsThePlaywrightMinorTheClientSpeaks()
    {
        var root = TestHelpers.FindSolutionRoot();
        var csproj = File.ReadAllText(Path.Combine(root, "Infrastructure", "Infrastructure.csproj"));
        var dockerfile = File.ReadAllText(Path.Combine(root, "DockerCompose", "camoufox", "Dockerfile"));

        var client = MinorOf(ClientVersion().Match(csproj));
        var baseImage = MinorOf(BaseImageVersion().Match(dockerfile));
        var core = MinorOf(CoreVersion().Match(dockerfile));

        baseImage.ShouldBe(client, "the camoufox base image must ship the Playwright minor the .NET client speaks");
        core.ShouldBe(client, "the camoufox playwright-core must be the Playwright minor the .NET client speaks");
    }

    // The launcher is installed at an exact version (which build it runs is the test below). The older
    // camoufox-js took whatever release was newest at build time: a rebuild could swap the browser with
    // no diff here, and the build it settled on deadlocked every request once uBlock Origin ran.
    [Fact]
    public void TheCamoufoxSidecar_PinsItsBrowserThroughAnExactLibraryVersion()
    {
        var root = TestHelpers.FindSolutionRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "DockerCompose", "camoufox", "Dockerfile"));

        dockerfile.ShouldNotContain("camoufox-js", Case.Sensitive,
            "camoufox-js fetches the newest browser release, not one paired with the library");
        dockerfile.ShouldNotContain("@camoufox/camoufox", Case.Sensitive,
            "upstream renamed it, and nothing newer is published under the old name");
        RetiredLibrary().IsMatch(dockerfile).ShouldBeFalse(
            "upstream renamed camoufox to camoucat, and the old name only installs the new one unpinned");
        LibraryVersion().IsMatch(dockerfile).ShouldBeTrue(
            "the camoufox sidecar must install camoucat at an exact version");
    }

    // The library's own pairing is not the build that runs: 159.0-beta.47, the one camoucat 0.5.11
    // fetches unasked, sometimes started a navigation and never asked for its page (a click waited
    // out its fifteen seconds; seen only beside a second suite, never on 158.0.1-beta.41 under the
    // same load). The build is named, so it moves when somebody has soaked the one it moves to.
    [Fact]
    public void TheCamoufoxSidecar_NamesTheBrowserBuildItRuns()
    {
        var root = TestHelpers.FindSolutionRoot();
        var dockerfile = File.ReadAllText(Path.Combine(root, "DockerCompose", "camoufox", "Dockerfile"));

        var set = PinnedBuild().Match(dockerfile);
        var fetched = FetchedBuild().Match(dockerfile);

        set.Success.ShouldBeTrue("the camoufox sidecar must make one named browser build the active one");
        fetched.Success.ShouldBeTrue("the camoufox sidecar must fetch a named browser build, not the library's default");
        fetched.Groups["build"].Value.ShouldBe(set.Groups["build"].Value, "the build fetched is the build made active");
    }

    private static string MinorOf(Match match)
    {
        match.Success.ShouldBeTrue("a Playwright version pin was not found where this test expects it");
        return $"{match.Groups["major"].Value}.{match.Groups["minor"].Value}";
    }

    [GeneratedRegex("""Include="Microsoft\.Playwright" Version="(?<major>\d+)\.(?<minor>\d+)""")]
    private static partial Regex ClientVersion();

    [GeneratedRegex(@"FROM mcr\.microsoft\.com/playwright:v(?<major>\d+)\.(?<minor>\d+)")]
    private static partial Regex BaseImageVersion();

    [GeneratedRegex(@"playwright-core@(?<major>\d+)\.(?<minor>\d+)")]
    private static partial Regex CoreVersion();

    [GeneratedRegex(@"\scamoucat@\d+\.\d+\.\d+(-[\w.]+)?\s")]
    private static partial Regex LibraryVersion();

    [GeneratedRegex(@"camoucat set official/\w+/(?<build>\d+(\.\d+)+-beta\.\d+)[\s;]")]
    private static partial Regex PinnedBuild();

    [GeneratedRegex(@"camoucat fetch official/(?<build>\d+(\.\d+)+-beta\.\d+)[\s;]")]
    private static partial Regex FetchedBuild();

    [GeneratedRegex(@"\scamoufox@")]
    private static partial Regex RetiredLibrary();
}
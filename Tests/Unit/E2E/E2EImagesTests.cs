using System.Text.RegularExpressions;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit.E2E;

public class E2EImagesTests
{
    // COPY ["Domain/Domain.csproj", "Domain/"] and COPY ["Domain/", "Domain/"] both name a
    // source directory the built image depends on. Stage-to-stage copies (--from=) carry no
    // host dependency, so they are skipped.
    private static readonly Regex _copySource = new(
        @"^\s*COPY\s+(?!--from=)\[\s*""(?<src>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Multiline);

    public static TheoryData<string> ImageNames() =>
        [.. E2EImages.All.Where(i => i.Context.Length == 0).Select(i => i.Name)];

    [Theory]
    [MemberData(nameof(ImageNames))]
    public void WatchedDirs_ForEveryDirectoryTheDockerfileCopies_ContainsThatDirectory(string imageName)
    {
        var spec = E2EImages.All.Single(i => i.Name == imageName);
        var solutionRoot = TestHelpers.FindSolutionRoot();

        var copied = CopiedSources(Path.Combine(solutionRoot, spec.Dockerfile));

        copied.ShouldNotBeEmpty($"{spec.Dockerfile} has no host COPY instructions — the regex likely stopped matching.");
        copied.Where(source => !spec.WatchedDirs.Any(watched => source == watched || source.StartsWith(watched + "/", StringComparison.Ordinal)))
            .ShouldBeEmpty(
                $"{spec.Dockerfile} copies these, but {imageName} does not watch them, "
                + "so edits to them will not trigger a rebuild and E2E tests will run against a stale image.");
    }

    // `<name>:latest` is the deployment's and every checkout's: whichever was built last. A test starts what
    // its spec names. (Deployment tests read that name off compose, and the smoke tier runs compose's.)
    [Fact]
    public void NoTest_StartsAnImageOfOursByTheNameEveryCheckoutShares()
    {
        var root = TestHelpers.FindSolutionRoot();
        var shared = new Regex($"\"({string.Join('|', E2EImages.All.Select(i => Regex.Escape(i.Name)))})(-tests)?:latest\"");

        new[] { "E2E", "Integration", "Eval", "Canary" }
            .SelectMany(tier => Directory.EnumerateFiles(Path.Combine(root, "Tests", tier), "*.cs", SearchOption.AllDirectories))
            .Where(file => shared.IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(root, file))
            .ShouldBeEmpty();
    }

    private static IReadOnlyList<string> CopiedSources(string dockerfilePath) =>
        [.. _copySource.Matches(File.ReadAllText(dockerfilePath))
            .Select(m => m.Groups["src"].Value.TrimEnd('/'))
            .Where(source => source.Length > 0)
            .Distinct()];
}
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.Unit;

// An address a page lands on is waited for with Expect(page).ToHaveURLAsync. Playwright's wait for a URL waits
// for the load event as well, which a loaded run can miss for the wait's whole time once the address is already
// there: RevokingAPasskeyOnTheAccountPage timed out at 30 s that way beside a second suite. testing.md said so,
// and a dozen such waits were written all the same.
public class UrlWaitConformanceTests
{
    [Fact]
    public void NoTest_WaitsForAnAddressWithWaitForUrl()
    {
        var root = TestHelpers.FindSolutionRoot();
        var banned = "WaitFor" + "URLAsync";

        var offenders = Directory.EnumerateFiles(Path.Combine(root, "Tests"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(file => File.ReadAllText(file).Contains(banned, StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(root, file))
            .Order()
            .ToList();

        offenders.ShouldBeEmpty($"These wait with {banned}; wait with Assertions.Expect(page).ToHaveURLAsync instead.");
    }
}
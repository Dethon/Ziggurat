using McpServerApps.Checks;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// Checks of one app may run at once (Checks:PerHousehold): each keeps its own folder until it ends.
public class CheckRunsTests
{
    private readonly string _checks = Path.Combine(Path.GetTempPath(), "apps-tests", Guid.NewGuid().ToString("N"), "checks");

    [Fact]
    public void ASecondCheckOfTheApp_LeavesTheRunningOnesFolder()
    {
        var runs = new CheckRuns();
        using var first = runs.Begin(_checks);
        File.WriteAllText(Path.Combine(first.Path, "report.json"), "{}");

        using var second = runs.Begin(_checks);

        File.Exists(Path.Combine(first.Path, "report.json")).ShouldBeTrue();
    }

    [Fact]
    public void AFolderNoRunningCheckHolds_IsSwept()
    {
        var runs = new CheckRuns();
        var crashed = Path.Combine(_checks, "run-crashed");
        var halfPublished = Path.Combine(_checks, "retired-crashed");
        Directory.CreateDirectory(crashed);
        Directory.CreateDirectory(halfPublished);
        runs.Begin(_checks).Dispose();
        var ended = runs.Begin(_checks);
        ended.Dispose();

        using var next = runs.Begin(_checks);

        Directory.Exists(crashed).ShouldBeFalse();
        Directory.Exists(halfPublished).ShouldBeFalse();
        Directory.Exists(ended.Path).ShouldBeFalse();
    }

    [Fact]
    public void TwoChecksPublishedOneAfterTheOther_LeaveTheLaterAsLatest()
    {
        var runs = new CheckRuns();
        using var first = runs.Begin(_checks);
        using var second = runs.Begin(_checks);
        File.WriteAllText(Path.Combine(first.Path, "report.json"), "first");
        File.WriteAllText(Path.Combine(second.Path, "report.json"), "second");

        runs.Publish(_checks, first);
        runs.Publish(_checks, second);

        File.ReadAllText(Path.Combine(_checks, AppChecks.LatestDirectory, "report.json")).ShouldBe("second");
        Directory.EnumerateDirectories(_checks).Select(Path.GetFileName).ShouldBe([AppChecks.LatestDirectory]);
    }
}
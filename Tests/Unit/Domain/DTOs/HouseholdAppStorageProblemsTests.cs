using Domain.DTOs.Household;
using Shouldly;

namespace Tests.Unit.Domain.DTOs;

// The app storage section's own rules, held on every save — the owners' page's and the operator's
// set-household-config alike: an app's limit is no fewer than none and no more than the section's ceiling, and
// is keyed by a built app's id. The limit an app's repository meets is its own, else the deployment's.
public class HouseholdAppStorageProblemsTests
{
    private static IReadOnlyList<string> ProblemsOf(AppStorageSection section) =>
        HouseholdSections.AppStorageSchema.Problems(HouseholdSections.AppStorageSchema.Write(section));

    [Fact]
    public void ASectionNeverSaved_SetsNoLimit() =>
        HouseholdSections.AppStorageSchema.Read(HouseholdSections.AppStorageSchema.Default).Apps.ShouldBeEmpty();

    [Fact]
    public void LimitsWithinTheirBounds_AreKeptAsSaved()
    {
        var section = new AppStorageSection
        {
            Apps = new Dictionary<string, int> { ["a1b2c3"] = AppStorageSection.MaxMebibytes, ["d4e5f6"] = 0 }
        };

        ProblemsOf(section).ShouldBeEmpty();
        HouseholdSections.AppStorageSchema.Read(HouseholdSections.AppStorageSchema.Write(section)).Apps
            .ShouldBe(section.Apps, ignoreOrder: true);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(AppStorageSection.MaxMebibytes + 1)]
    public void AnAppsLimitOutsideItsBounds_IsRefused(int mebibytes) =>
        ProblemsOf(new AppStorageSection { Apps = new Dictionary<string, int> { ["a1b2c3"] = mebibytes } })
            .ShouldHaveSingleItem().ShouldContain("app a1b2c3's storage limit");

    [Fact]
    public void ALimitKeyedByNoBuiltAppsId_IsRefused() =>
        ProblemsOf(new AppStorageSection { Apps = new Dictionary<string, int> { ["../x"] = 5 } })
            .ShouldHaveSingleItem().ShouldContain("no built app's id");

    [Fact]
    public void TheLimit_IsTheAppsOwnInBytes_ElseTheDeployments()
    {
        var section = new AppStorageSection { Apps = new Dictionary<string, int> { ["a1b2c3"] = 2048 } };

        section.BytesOf("a1b2c3", deployment: 500).ShouldBe(2048L * 1024 * 1024);
        section.BytesOf("d4e5f6", deployment: 500).ShouldBe(500);
    }

    [Fact]
    public void ALimitPastTheCeiling_MeetsTheCeiling() =>
        new AppStorageSection { Apps = new Dictionary<string, int> { ["a1b2c3"] = AppStorageSection.MaxMebibytes * 2 } }
            .BytesOf("a1b2c3", deployment: 500).ShouldBe(AppStorageSection.MaxMebibytes * 1024L * 1024);
}
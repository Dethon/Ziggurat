using Shouldly;
using Tests.E2E.Fixtures;
using WebChat.Client.Components.Admin;

namespace Tests.Unit.WebChat.Client.Components;

// What an admin page says of a time, beyond how one is written (WrittenTimeTests).
public sealed class AdminTimeTests
{
    [Fact]
    public void AZone_IsShownByTheTimeThereNow_AndOneNobodyKnowsByNothing()
    {
        var now = new DateTimeOffset(2026, 12, 30, 10, 5, 0, TimeSpan.Zero);

        AdminTime.NowIn("Europe/Madrid", now).ShouldBe("Wednesday, 11:05");
        AdminTime.NowIn("Europe/Madird", now).ShouldBeNull();
        AdminTime.NowIn("", now).ShouldBeNull();
    }

    [Fact]
    public void NoAdminPage_FormatsATimeItself()
    {
        var root = Path.Combine(TestHelpers.FindSolutionRoot(), "WebChat.Client");
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "Pages", "Admin"), "*.razor")
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "Components", "Admin"), "*.razor"))
            .Where(file => File.ReadAllText(file).Contains("ToLocalTime()"))
            .Select(Path.GetFileName)
            .ToList();

        offenders.ShouldBeEmpty("an admin page writes a time with AdminTime.Of");
    }
}
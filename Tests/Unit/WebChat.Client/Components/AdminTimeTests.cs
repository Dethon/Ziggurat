using Shouldly;
using Tests.E2E.Fixtures;
using WebChat.Client.Components.Admin;

namespace Tests.Unit.WebChat.Client.Components;

// When something happened, written the one way the operator's dashboard writes it — day first, a
// 24-hour clock, in the reader's own zone — rather than by whatever culture the browser reports, which
// put "11/1/2026 11:03 PM" on an owner's page beside the dashboard's "01/11/2026 23:03".
public sealed class AdminTimeTests
{
    [Fact]
    public void AnInstant_IsWrittenDayFirstOnATwentyFourHourClockInTheReadersZone()
    {
        var madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");

        AdminTime.Of(new DateTimeOffset(2026, 11, 1, 22, 3, 0, TimeSpan.Zero), madrid).ShouldBe("01/11/2026 23:03");
    }

    // What a row says beside a key or a server: how long ago, and past a month the day, since "87 days ago" is
    // worked out on fingers. A server's clock a little ahead of the reader's is still "just now".
    [Theory]
    [InlineData(-120, "just now")]
    [InlineData(20, "just now")]
    [InlineData(60, "1 minute ago")]
    [InlineData(59 * 60, "59 minutes ago")]
    [InlineData(3600, "1 hour ago")]
    [InlineData(23 * 3600, "23 hours ago")]
    [InlineData(24 * 3600, "1 day ago")]
    [InlineData(30 * 24 * 3600, "30 days ago")]
    [InlineData(31 * 24 * 3600, "on 29/11/2026")]
    public void HowLongAgo_IsSaidInTheLargestWholeUnit_ThenAsTheDay(int secondsAgo, string said)
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

        AdminTime.Ago(now.AddSeconds(-secondsAgo), now, TimeZoneInfo.Utc).ShouldBe(said);
    }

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
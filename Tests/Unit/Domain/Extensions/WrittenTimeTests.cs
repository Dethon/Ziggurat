using Domain.Extensions;
using Shouldly;

namespace Tests.Unit.Domain.Extensions;

// When something happened, written the one way the operator's dashboard writes it — day first, a
// 24-hour clock, in the zone it is read in — rather than by whatever culture the browser reports, which
// put "11/1/2026 11:03 PM" on an owner's page beside the dashboard's "01/11/2026 23:03".
public sealed class WrittenTimeTests
{
    [Fact]
    public void AnInstant_IsWrittenDayFirstOnATwentyFourHourClockInTheZone()
    {
        var madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");

        WrittenTime.Of(new DateTimeOffset(2026, 11, 1, 22, 3, 0, TimeSpan.Zero), madrid).ShouldBe("01/11/2026 23:03");
    }

    // What a row says beside a key, a server or a device: how long ago, and past a month the day, since "87 days
    // ago" is worked out on fingers. A server's clock a little ahead of the reader's is still "just now".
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

        WrittenTime.Ago(now.AddSeconds(-secondsAgo), now, TimeZoneInfo.Utc).ShouldBe(said);
    }
}
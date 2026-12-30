using System.Globalization;
using Domain.DTOs.Metrics;
using Shouldly;
using WebChat.Client.Components.Admin;

namespace Tests.Unit.WebChat.Client.Components;

// The usage page's figures as a person reads them.
public sealed class UsageFiguresTests
{
    [Theory]
    [InlineData(945, "945")]
    [InlineData(12_345, "12.3K")]
    [InlineData(999_960, "1M")]
    [InlineData(52_373_795, "52.4M")]
    [InlineData(1_200_000_000, "1.2B")]
    public void AHeadlineCount_IsShortened(long value, string shown) => UsageFigures.Short(value).ShouldBe(shown);

    [Theory]
    [InlineData(0, "0 s")]
    [InlineData(42.4, "42 s")]
    [InlineData(75.5, "1 min 16 s")]
    [InlineData(4821.5, "1 h 20 min")]
    public void HowLongWasHeard_IsSaidInHoursMinutesAndSeconds(double seconds, string shown) =>
        UsageFigures.Duration(seconds).ShouldBe(shown);

    // Money in a column reads by its decimal point, so every cost has cents; what is under one is not nothing.
    [Theory]
    [InlineData("0", "$0.00")]
    [InlineData("0.004", "< $0.01")]
    [InlineData("0.4567", "$0.46")]
    [InlineData("31.4821", "$31.48")]
    [InlineData("1234.5", "$1,234.50")]
    public void ACost_IsWrittenInCents(string value, string shown) =>
        UsageFigures.Cost(decimal.Parse(value, CultureInfo.InvariantCulture)).ShouldBe(shown);

    // The bar beside a cost: its share of the costliest, so the first line fills it. One that cost
    // little still shows.
    [Fact]
    public void EachLinesBar_IsItsShareOfTheCostliest()
    {
        UsageLine[] lines = [new("Jonas", 100, 4m), new("Nabu", 50, 1m), new("Chef", 20, 0.01m), new("Free", 10, 0m)];

        lines.Select(line => UsageFigures.Share(line, lines)).ShouldBe([100, 25, 1, 0]);
    }

    [Fact]
    public void AMonthThatCostNothing_DrawsNoBar()
    {
        UsageLine[] lines = [new("Jonas", 100, 0m)];

        UsageFigures.Share(lines[0], lines).ShouldBe(0);
    }
}
using Infrastructure.Clients.Browser;
using Shouldly;

namespace Tests.Unit.Infrastructure;

// Whatever the language of the browser: its order of a date's parts is its own, and any it reads so is what was typed.
public class TypedValueTests
{
    [Theory]
    [InlineData("31/01/2026", "2026-01-31", true)]
    [InlineData("31.01.2026", "2026-01-31", true)]
    [InlineData("31-1-2026", "2026-01-31", true)]
    [InlineData("01/02/2026", "2026-01-02", true)]
    [InlineData("01/02/2026", "2026-02-01", true)]
    [InlineData("31012026", "2026-01-31", true)]
    [InlineData("31/01/2026 14:30", "2026-01-31T14:30", true)]
    [InlineData("310120261430", "2026-01-31T14:30", true)]
    [InlineData("1430", "14:30", true)]
    [InlineData("31/01/26", "0026-01-31", false)]
    [InlineData("01/31/2026", "2026-01-03", false)]
    [InlineData("02:30 PM", "02:30", false)]
    [InlineData("half past two", "02:02", false)]
    [InlineData("31/01/2026", "", false)]
    public void AMoment_IsHeldWhereItIsTheOneTyped(string typed, string held, bool isHeld) =>
        TypedValue.IsHeld(typed, held, isNumber: false).ShouldBe(isHeld);

    [Theory]
    [InlineData("12,5", "12.5", true)]
    [InlineData("1.234,5", "1234.5", true)]
    [InlineData("-12", "-12", true)]
    [InlineData("-12", "12", false)]
    [InlineData("120", "99", false)]
    [InlineData("two", "", false)]
    [InlineData("", "", true)]
    public void ANumber_IsHeldWhereItsDigitsAre(string typed, string held, bool isHeld) =>
        TypedValue.IsHeld(typed, held, isNumber: true).ShouldBe(isHeld);
}
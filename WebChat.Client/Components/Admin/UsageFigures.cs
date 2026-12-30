using System.Globalization;
using Domain.DTOs.Metrics;

namespace WebChat.Client.Components.Admin;

// A month's figures as the usage page writes them: counts whole in the tables and shortened in the headline.
public static class UsageFigures
{
    private static readonly (double Unit, string Suffix)[] _units = [(1e9, "B"), (1e6, "M"), (1e3, "K")];

    public static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    // In cents, so a column of costs lines up; the page keeps the whole figure under the pointer.
    public static string Cost(decimal value) =>
        value is > 0 and < 0.01m ? "< $0.01" : string.Create(CultureInfo.InvariantCulture, $"${value:N2}");

    public static string ExactCost(decimal value) => string.Create(CultureInfo.InvariantCulture, $"${value:0.00####}");

    // The unit is picked by what is shown: 999,960 is a million to one decimal, not a thousand thousands.
    public static string Short(long value) =>
        _units.Where(u => value >= u.Unit * 0.99995)
            .Select(u => string.Create(CultureInfo.InvariantCulture, $"{value / u.Unit:0.#}{u.Suffix}"))
            .FirstOrDefault() ?? Count(value);

    public static string Duration(double seconds) => TimeSpan.FromSeconds(Math.Round(seconds)) switch
    {
        { TotalMinutes: < 1 } span => $"{span.Seconds} s",
        { TotalHours: < 1 } span => $"{span.Minutes} min {span.Seconds} s",
        var span => $"{(int)span.TotalHours} h {span.Minutes} min"
    };

    // A line's bar, in percent of the costliest line's: at least one, so a line that cost anything has a bar.
    public static int Share(UsageLine line, IReadOnlyList<UsageLine> lines) =>
        line.Cost > 0 ? Math.Max(1, (int)Math.Round(line.Cost / lines.Max(l => l.Cost) * 100)) : 0;
}
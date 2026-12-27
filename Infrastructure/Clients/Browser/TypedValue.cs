using System.Globalization;
using System.Text.RegularExpressions;

namespace Infrastructure.Clients.Browser;

// Whether what a date, a time or a number field holds is what was typed in it. It is typed as its page shows it, in an
// order and with marks that are only the field's to know, and held always one way: 2026-01-31, 14:30, 12.5.
internal static partial class TypedValue
{
    // The order of a date's parts, where the text does not tell it.
    private static readonly DateTimeFormatInfo[] _orders =
        [new() { ShortDatePattern = "MM/dd/yyyy" }, new() { ShortDatePattern = "dd/MM/yyyy" }];

    private static readonly string[] _dates = ["MMddyyyy", "ddMMyyyy", "yyyyMMdd"];
    private static readonly string[] _times = ["HHmm", "hhmmtt"];

    // Digits alone, one part after another.
    private static readonly string[] _unparted =
        [.. _dates, .. _times, .. _dates.SelectMany(date => _times.Select(time => date + time))];

    public static bool IsHeld(string typed, string held, bool isNumber) =>
        string.IsNullOrWhiteSpace(typed) || (held != "" && (isNumber ? Digits(typed) == Digits(held) : IsMoment(typed, held)));

    private static string Digits(string number) => NoDigit.Replace(number, "");

    private static bool IsMoment(string typed, string held) =>
        DateTime.TryParse(held, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var at)
        && (_orders.Any(order => DateTime.TryParse(typed, order, DateTimeStyles.NoCurrentDateDefault, out var told) && told == at)
            || (DateTime.TryParseExact(typed.Replace(" ", ""), _unparted, CultureInfo.InvariantCulture,
                    DateTimeStyles.NoCurrentDateDefault, out var run) && run == at));

    [GeneratedRegex("[^0-9-]")]
    private static partial Regex NoDigit { get; }
}
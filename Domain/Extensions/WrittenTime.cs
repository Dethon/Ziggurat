using System.Globalization;

namespace Domain.Extensions;

// How the household's own pages write when something happened: the admin area's and the account page's. Never by a
// culture, which wrote "11/1/2026 11:03 PM" beside the dashboard's "01/11/2026 23:03".
public static class WrittenTime
{
    public static string Of(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    // How long ago, for a line read at a glance (the instant itself is in its title): in the largest whole unit,
    // and as the day once past a month.
    public static string Ago(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone) => (now - at) switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalHours: < 1 } ago => Counted((int)ago.TotalMinutes, "minute"),
        { TotalDays: < 1 } ago => Counted((int)ago.TotalHours, "hour"),
        { TotalDays: < 31 } ago => Counted((int)ago.TotalDays, "day"),
        _ => $"on {TimeZoneInfo.ConvertTime(at, zone).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}"
    };

    private static string Counted(int count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")} ago";
}
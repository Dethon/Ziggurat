using System.Globalization;

namespace WebChat.Client.Components.Admin;

// When something happened, as the operator's dashboard writes it: day first, a 24-hour clock, in the
// reader's own zone — never by the browser's culture, which wrote "11/1/2026 11:03 PM" beside the
// dashboard's "01/11/2026 23:03".
public static class AdminTime
{
    public static string Of(DateTimeOffset at) => Of(at, TimeZoneInfo.Local);

    public static string Of(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    // How long ago, for a row read at a glance (AdminWhen carries the instant itself): in the largest whole unit,
    // and as the day once past a month.
    public static string Ago(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone) => (now - at) switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalHours: < 1 } ago => Counted((int)ago.TotalMinutes, "minute"),
        { TotalDays: < 1 } ago => Counted((int)ago.TotalHours, "hour"),
        { TotalDays: < 31 } ago => Counted((int)ago.TotalDays, "day"),
        _ => $"on {TimeZoneInfo.ConvertTime(at, zone).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}"
    };

    // The time it is now in a zone, by which an owner sees they named the one they meant; null for no zone.
    public static string? NowIn(string zoneId, DateTimeOffset now) =>
        zoneId.Length > 0 && TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone)
            ? TimeZoneInfo.ConvertTime(now, zone).ToString("dddd, HH:mm", CultureInfo.InvariantCulture)
            : null;

    private static string Counted(int count, string unit) => $"{count} {unit}{(count == 1 ? "" : "s")} ago";
}
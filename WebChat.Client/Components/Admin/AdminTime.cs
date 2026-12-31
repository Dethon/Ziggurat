using System.Globalization;
using Domain.Extensions;

namespace WebChat.Client.Components.Admin;

// When something happened, as an admin page writes it: in the reader's own zone.
public static class AdminTime
{
    public static string Of(DateTimeOffset at) => WrittenTime.Of(at, TimeZoneInfo.Local);

    public static string Ago(DateTimeOffset at, DateTimeOffset now) => WrittenTime.Ago(at, now, TimeZoneInfo.Local);

    // The time it is now in a zone, by which an owner sees they named the one they meant; null for no zone.
    public static string? NowIn(string zoneId, DateTimeOffset now) =>
        zoneId.Length > 0 && TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone)
            ? TimeZoneInfo.ConvertTime(now, zone).ToString("dddd, HH:mm", CultureInfo.InvariantCulture)
            : null;
}
using System.Text.Json.Nodes;

namespace Domain.Tools.HomeAssistant.Vfs;

// The window a recorder read covers, resolved once for both reads: a length counted back from the
// end (now, or the end given), or an explicit start that excludes the length. Strings stay the
// caller's (HaDateTimeText); the one the mount makes up, now, is said on the home's clock since
// the payload echoes it.
internal static class HaWindow
{
    public static (string Start, string End) Resolve(
        JsonObject data, TimeProvider time, string lengthArgument, Func<double, TimeSpan> length, double defaultLength,
        TimeZoneInfo? homeZone)
    {
        var given = Positive(data, lengthArgument);
        var start = Text(data, "start_date_time");
        var end = Text(data, "end_date_time");

        if (given is not null && start is not null)
        {
            throw new ArgumentException($"Give either --{lengthArgument} or --start_date_time, not both.");
        }

        var now = HaDateTimeText.Now(time, homeZone);
        if (start is not null)
        {
            return (start, end ?? now);
        }

        end ??= now;
        return (Reach(end, "end_date_time", lengthArgument, -(given ?? defaultLength), length), end);
    }

    // The window's other end, a length away from the one there is.
    public static string Reach(
        string from, string fromArgument, string lengthArgument, double by, Func<double, TimeSpan> length)
    {
        try
        {
            return HaDateTimeText.Shift(from, length(by), fromArgument);
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException)
        {
            throw new ArgumentException(
                $"--{lengthArgument} reaches past every date there is, counted from {from}: give a smaller one.");
        }
    }

    // The parser hands a text field over as a string; a structured value (a JSON description the
    // parser left as an object) is written back out as its JSON.
    public static string? Text(JsonObject data, string name) => data[name] switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => string.IsNullOrWhiteSpace(text) ? null : text,
        JsonNode node => node.ToJsonString(),
        null => null
    };

    public static double? Positive(JsonObject data, string name)
    {
        if (data[name] is not JsonValue value)
        {
            return null;
        }
        var number = value.GetValue<double>();
        return number > 0
            ? number
            : throw new ArgumentException($"--{name} expects a positive number, got {number}.");
    }

    public static int? WholeNumber(JsonObject data, string name)
    {
        var number = Positive(data, name);
        if (number is null)
        {
            return null;
        }
        if (number % 1 != 0)
        {
            throw new ArgumentException($"--{name} expects a whole number, got {number}.");
        }
        return number <= int.MaxValue
            ? (int)number
            : throw new ArgumentException($"--{name} expects a whole number up to {int.MaxValue}, got {number}.");
    }
}
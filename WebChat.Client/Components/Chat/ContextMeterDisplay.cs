using System.Globalization;
using Domain.DTOs.WebChat;

namespace WebChat.Client.Components.Chat;

// What the pill over a conversation says of it (ContextMeter): how much its model is reading now, short
// enough to glance at, and in the panel it opens the whole of what the conversation has cost.
public static class ContextMeterDisplay
{
    private const string Unknown = "—";

    // Nothing while no request of the conversation's own has been counted: there is no size to show.
    public static string? Pill(ConversationUsage? usage) =>
        usage?.ContextTokens is { } context ? Short(context) : null;

    // How full the conversation is, 0 to 1, against where it is summarised or else what its model
    // holds; none where neither is known.
    public static double? Filled(ConversationUsage usage) =>
        usage is { ContextTokens: { } context, ContextLimit: > 0 and var limit }
            ? Math.Clamp((double)context / limit, 0, 1)
            : null;

    public static string? Limit(ConversationUsage usage) => usage switch
    {
        { SummarisedAtTokens: { } size } => $"Summarised at {Short(size)}",
        { WindowTokens: { } window } => $"Model holds {Short(window)}",
        _ => null
    };

    public static string? Title(ConversationUsage usage)
    {
        if (usage.ContextTokens is not { } context)
        {
            return null;
        }

        var said = string.Create(CultureInfo.InvariantCulture, $"About {context:N0} tokens in context");
        return Filled(usage) is { } filled
            ? $"{said}, {Percent(filled)} of {(usage.SummarisedAtTokens is null ? "what the model holds" : "where the conversation is summarised")}"
            : said;
    }

    // What the totals are totals of, so nobody reads them as the context's.
    public static string Counted(ConversationUsage usage) =>
        $"Totals over {usage.Requests.ToString("N0", CultureInfo.InvariantCulture)} model {(usage.Requests == 1 ? "request" : "requests")}: every round of every turn, with summaries and workers.";

    public static string Whole(long? tokens) =>
        tokens is { } count ? count.ToString("N0", CultureInfo.InvariantCulture) : Unknown;

    public static string Rate(ConversationUsage usage) =>
        usage.CacheHitRate is { } rate ? Percent(rate) : Unknown;

    public static string Percent(double share) =>
        Math.Round(share * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";

    // Three figures at most: a decimal only where the count is small enough for it to say something.
    public static string Short(long tokens) => tokens switch
    {
        >= 999_500 => Scaled(tokens / 1_000_000d) + "M",
        >= 1_000 => Scaled(tokens / 1_000d) + "k",
        _ => tokens.ToString(CultureInfo.InvariantCulture)
    };

    private static string Scaled(double count) =>
        count.ToString(count < 99.95 ? "0.#" : "0", CultureInfo.InvariantCulture);
}
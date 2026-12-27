using McpServerSugary.Refusals;

namespace McpServerSugary.Store;

// What a day of her calendar can say besides her words. The codes are the wire's and the mount's; the
// app words them in her language and draws each its own icon. Kept in this order, each once.
public static class DayEntries
{
    public static readonly IReadOnlyList<string> Flows = ["spotting", "light", "medium", "heavy"];

    public static readonly IReadOnlyList<string> Symptoms =
    [
        "cramps", "headache", "back_pain", "tender_breasts", "bloating", "nausea", "tiredness", "mood_swings",
        "cravings", "acne"
    ];

    public static Refusal? Problem(string? flow, IEnumerable<string> symptoms) =>
        flow is not null && !Flows.Contains(flow)
            ? new Refusal(RefusalCode.UnknownWord, "A flow is spotting, light, medium or heavy.", ("field", "flow"))
            : symptoms.FirstOrDefault(code => !Symptoms.Contains(code)) is { } unknown
                ? new Refusal(RefusalCode.UnknownWord, $"Not a symptom Sugary knows: {unknown}.", ("field", "symptoms"))
                : null;

    public static IReadOnlyList<string> Ordered(IEnumerable<string> codes)
    {
        var said = codes.ToHashSet(StringComparer.Ordinal);
        return [.. Symptoms.Where(said.Contains)];
    }

    public static IReadOnlyList<string> Split(string stored) =>
        stored == "" ? [] : stored.Split(',');

    public static string Join(IEnumerable<string> codes) => string.Join(',', Ordered(codes));
}
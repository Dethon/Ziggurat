using Domain.Tools;

namespace Domain.Apps;

// What a viewer picks in a built app (a level, hours), spelled once for the client library that asks and
// the apps server that answers: each operation a POST to OriginPath/<operation> on the app's own origin.
// They are always the viewer's own: no operation names whose.
public static class AppViewerSettings
{
    public const string OriginPath = "/_settings";

    public static class Operations
    {
        // `{}`, answered with the viewer's under ValueField: null until any were saved.
        public const string Get = "get";

        // The new value, as one JSON value and nothing round it; null forgets them.
        public const string Set = "set";

        public static readonly IReadOnlyList<string> All = [Get, Set];
    }

    public const string ValueField = "value";

    public static ToolErrorResult Takes(int maxBytes) => ToolError.Result(ToolError.Codes.InvalidArgument,
        $"Settings are one JSON value of at most {maxBytes} bytes, nested at most 32 deep, with no half of a character "
        + "(a string cut through an emoji). What was saved before is as it was.",
        "Save only what the viewer picks.");

    public static ToolErrorResult TooOften(int limit) => ToolError.RateLimited(
        $"This page has reached its limit of {limit} saves of its settings a minute, so nothing was saved.",
        "Save on a tap, never in a loop; it may again within the minute.");
}
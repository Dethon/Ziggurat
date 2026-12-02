namespace McpServerSugary.Store;

// What makes a blood reading one the log keeps. Each answer is the sentence the refusal says, or null.
public static class BloodReadingRules
{
    // A meter's own range: under it a meter shows LO and over it HI, neither a number to keep.
    public const double Lowest = 20;
    public const double Highest = 600;

    // Her phone's clock can be a little ahead of the server's.
    public static readonly TimeSpan FutureSlack = TimeSpan.FromMinutes(5);

    private const int MaxNoteLength = 200;

    public static string? Problem(double? mgPerDl, DateTimeOffset? measuredAt, string? note, DateTimeOffset now) =>
        (mgPerDl, measuredAt) switch
        {
            (_, null) => "A blood reading needs the time it was taken.",
            (not (>= Lowest and <= Highest), _) => $"A blood reading is between {Lowest:0} and {Highest:0} mg/dL.",
            _ when Note(note)?.Length > MaxNoteLength => $"A note can be at most {MaxNoteLength} characters.",
            (_, { } at) when at > now + FutureSlack => "A blood reading can't be in the future.",
            _ => null
        };

    public static string? Note(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();
}
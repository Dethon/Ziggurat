namespace Domain.DTOs.Voice;

public record AnnounceResponse
{
    public required string AnnouncementId { get; init; }
    public required IReadOnlyList<AnnouncementOutcome> Satellites { get; init; }

    // The longest the hub waits for an alert's words before it answers without them (user's decision, 2026-12-27),
    // which whoever announces has to wait out.
    public static readonly TimeSpan WordsWithin = TimeSpan.FromSeconds(10);

    // The alert rings with its tone alone: speech failed, so nobody there can tell what it is about.
    // Only said of an alert that came with an AlertId, whose words the hub waits for.
    public bool Wordless { get; init; }
}
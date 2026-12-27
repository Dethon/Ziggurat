namespace Domain.DTOs.Voice;

public record AnnounceResponse
{
    public required string AnnouncementId { get; init; }
    public required IReadOnlyList<AnnouncementOutcome> Satellites { get; init; }

    // The alert rings with its tone alone: speech failed, so nobody there can tell what it is about.
    // Only said of an alert that came with AlertIds, whose words the hub waits for.
    public bool Wordless { get; init; }
}
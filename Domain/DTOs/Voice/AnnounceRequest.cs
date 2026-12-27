namespace Domain.DTOs.Voice;

public record AnnounceRequest
{
    public required AnnounceTarget Target { get; init; }
    public required string Text { get; init; }
    public string? Voice { get; init; }
    public AnnouncePriority Priority { get; init; } = AnnouncePriority.Normal;
    public InsistentOptions? Insistent { get; init; }
    public AnnounceKind Kind { get; init; } = AnnounceKind.Alarm;

    // The ids an insistent alert rings under on its people's channels, when whoever raised it can ring
    // it there too. The hub then answers once it knows whether the words were spoken, ends the alert
    // here when one of these is dismissed there, and says when it was dismissed here.
    public IReadOnlyList<string> AlertIds { get; init; } = [];
}
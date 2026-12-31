using JetBrains.Annotations;

namespace Domain.DTOs.Mail;

// One page of what happened in a folder since a cursor. From no cursor it is every message the folder holds, newest
// first. Cursor continues it: while More, at the next page, and after that at whatever happens later.
[PublicAPI]
public sealed record MailChanges(
    IReadOnlyList<MailEnvelope> Messages, IReadOnlyList<string> Left, string Cursor, bool More);

// A message without its text. A change says only what changed, so a null here is "as it was"; a message seen for the
// first time says everything (IsWhole).
[PublicAPI]
public sealed record MailEnvelope(string Id)
{
    // The conversation it is in, as the provider names it.
    public string? ThreadId { get; init; }
    public DateTimeOffset? ReceivedAt { get; init; }
    public MailAddress? From { get; init; }
    public IReadOnlyList<MailAddress>? To { get; init; }
    public IReadOnlyList<MailAddress>? Cc { get; init; }
    public string? Subject { get; init; }
    public bool? IsRead { get; init; }
    public bool? IsFlagged { get; init; }
    public bool? IsDraft { get; init; }
    public bool? HasAttachments { get; init; }
    public MailImportance? Importance { get; init; }
    public IReadOnlyList<string>? Categories { get; init; }

    public bool IsWhole => ReceivedAt is not null;

    // Nothing of a message is ever logged.
    public override string ToString() => $"{nameof(MailEnvelope)} {{ IsWhole = {IsWhole} }}";
}

// Either may be empty: a draft is from nobody, and a sender may give no name.
[PublicAPI]
public sealed record MailAddress(string Name, string Address)
{
    public static readonly MailAddress Nobody = new("", "");

    public override string ToString() => nameof(MailAddress);
}

public enum MailImportance
{
    Low,
    Normal,
    High
}
using System.Globalization;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail.Vfs;

// What an answer from the index leaves out: what it does not hold yet and how old it is, or null where it is the mailboxes
// as they are.
internal static class MailStanding
{
    public static string? Of(
        string mountPoint, IReadOnlyList<(IndexedMailbox Mailbox, MailTree Tree)> mailboxes, IReadOnlyDictionary<string, MailTrouble> troubles,
        TimeZoneInfo zone) =>
        Joined([.. mailboxes.Select(at => StandingOf(
            $"{mountPoint}/{at.Mailbox.Directory}", at.Mailbox, [.. at.Tree.Folders.Where(place => !place.Folder.IsCopied)],
            troubles.TryGetValue(at.Mailbox.Id, out var trouble) ? trouble : null, zone))]);

    private static string? StandingOf(string at, IndexedMailbox mailbox, IReadOnlyList<MailPlace> filling, MailTrouble? trouble, TimeZoneInfo zone)
    {
        var asItWas = (mailbox.RefreshedAt ?? mailbox.BegunAt) is { } known
            ? $"what is here is as it was at {Written(known, zone)}"
            : "nothing of it is here";
        return (mailbox, trouble) switch
        {
            ({ Ended: true }, _) =>
                $"The sign-in of {at} has ended, so {asItWas}: its person links it again under Mailboxes on their account page.",
            (_, MailTrouble.NoMailbox) =>
                $"The account linked as {at} has no mailbox of its own, so there is no mail of it to read: its person links another "
                + "under Mailboxes on their account page.",
            ({ BegunAt: null }, _) => $"{at} was linked lately and nothing of it is here yet: ask again in a while.",
            (_, MailTrouble.Behind) => Joined($"{at} could not be brought up to date just now, so {asItWas}.", Filling(at, filling, zone)),
            _ => Filling(at, filling, zone)
        };
    }

    private static string? Filling(string at, IReadOnlyList<MailPlace> filling, TimeZoneInfo zone) => filling switch
    {
        [] => null,
        _ when filling.Any(place => place.Folder.CopiedBackTo is null) =>
            $"{at} is still being copied for the first time, newest first: only its newest messages are here yet, and an answer "
            + "counts those alone.",
        // The minute after the oldest copied, since others may have come in the same one.
        _ => $"{at} is still being copied for the first time, newest first: every message since "
             + $"{Written(filling.Max(place => place.Folder.CopiedBackTo)!.Value.AddMinutes(1), zone)} is here, and older ones are "
             + "not all."
    };

    private static string Written(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string? Joined(params IReadOnlyList<string?> notes) =>
        notes.OfType<string>().ToList() is { Count: > 0 } said ? string.Join(' ', said) : null;
}
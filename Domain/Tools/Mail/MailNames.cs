using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Domain.DTOs.Mail;

namespace Domain.Tools.Mail;

// How a message and a mail folder are spelled as one segment of a path. A message's is its date, who and subject for the
// reader, and its key, which alone finds it. A folder's is its name, percent-encoded only where a path or a glob would
// read it as something else, so it is never taken for a message's.
public static partial class MailNames
{
    public const string OperationsName = "operations";
    public const string RulesName = "rules";
    public const string RuleEnding = ".json";
    public const string ContactsName = "contacts";
    public const string ContactEnding = ".json";

    private const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";
    private const string DateFormat = "yyyy-MM-dd'T'HHmm";

    // A directory entry holds 255 bytes; these and the date, the key and what joins them stay under it.
    private const int WhoBytes = 60;
    private const int SubjectBytes = 120;
    private const int StemBytes = 200;
    private const int EndingBytes = 20;

    [GeneratedRegex(@"(?:^|\s)~k([0-9a-z]{1,6})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyAtTheEnd();

    [GeneratedRegex(@"(?:^|\s)~c([0-9a-z]{1,6})(?:\.json)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContactKeyAtTheEnd();

    [GeneratedRegex("%(?=[0-9A-Fa-f]{2})", RegexOptions.CultureInvariant)]
    private static partial Regex ReadAsAnEscape();

    [GeneratedRegex("^o([0-9a-z]{1,6})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnOperation();

    public static string KeyOf(int number) => $"~k{DigitsOf(number)}";

    // The number a segment's key names; null for a segment that is no message's.
    public static int? NumberIn(string segment) => NumberOf(KeyAtTheEnd().Match(segment));

    // A contact's, and the number its file's name has. Null for a name with none.
    public static string ContactKeyOf(int number) => $"~c{DigitsOf(number)}";

    public static int? ContactIn(string segment) => NumberOf(ContactKeyAtTheEnd().Match(segment));

    // A contact's file: what it is called, for the reader, and its key, which alone finds it.
    public static string ContactSegment(int number, string label) =>
        $"{(Cut(Plain(label), WhoBytes) is { Length: > 0 } words ? $"{words} " : "")}{ContactKeyOf(number)}{ContactEnding}";

    // An operation's id, and the number one names. No tilde: it is no part of a path a sender's words are in.
    public static string OperationOf(int number) => $"o{DigitsOf(number)}";

    public static int? OperationIn(string id) => NumberOf(AnOperation().Match(id));

    private static string DigitsOf(int number)
    {
        var digits = new StringBuilder();
        for (var left = number; left > 0; left /= Digits.Length)
        {
            digits.Insert(0, Digits[left % Digits.Length]);
        }

        return digits.ToString();
    }

    private static int? NumberOf(Match written)
    {
        var number = written.Success
            ? written.Groups[1].Value.ToLowerInvariant().Aggregate(0L, (sum, digit) => sum * Digits.Length + Digits.IndexOf(digit))
            : 0;
        return number is > 0 and <= int.MaxValue ? (int)number : null;
    }

    // `sent`: a message in Sent or Drafts is told by whom it is to, since every one is from the mailbox's own person.
    public static string MessageSegment(IndexedMessage message, TimeZoneInfo zone, bool sent = false)
    {
        var date = TimeZoneInfo.ConvertTime(message.ReceivedAt, zone).ToString(DateFormat, CultureInfo.InvariantCulture);
        var who = sent
            ? message.To.Length == 0 ? "" : $"To {message.To}"
            : message.FromName.Length > 0 ? message.FromName : message.FromAddress;
        var words = string.Join(" - ", new[] { Cut(Plain(who), WhoBytes), Cut(Plain(message.Subject), SubjectBytes) }
            .Where(part => part.Length > 0));
        return words.Length == 0 ? $"{date} {KeyOf(message.Number)}" : $"{date} {words} {KeyOf(message.Number)}";
    }

    public static string FolderSegment(string name)
    {
        var escaped = string.Concat(ReadAsAnEscape().Replace(name, "%25").Select(c =>
            c is '/' or '*' or '?' or '{' or '}' || char.IsControl(c) ? $"%{(int)c:X2}" : c.ToString()));
        return escaped switch
        {
            "" => "%20",
            "." or ".." => escaped.Replace(".", "%2E", StringComparison.Ordinal),
            _ when KeyAtTheEnd().IsMatch(escaped) => $"{escaped[..escaped.LastIndexOf('~')]}%7E{escaped[(escaped.LastIndexOf('~') + 1)..]}",
            _ => escaped
        };
    }

    // The name a segment spells: FolderSegment turned round.
    public static string FolderNameOf(string segment) => Uri.UnescapeDataString(segment).Trim();

    // What came attached as the files of a message's attachments/, in the order it came: by the names it came with, a second
    // of one name by its number, and a message as the text it is read as.
    public static IReadOnlyList<AttachedFile> Attached(IReadOnlyList<MailAttachment> attachments)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. attachments.Select(attachment =>
            {
                var named = Plain(attachment.Name).Normalize() is var name && name.Any(c => c != '.') ? name : "attachment";
                var (stem, ending) = attachment.Kind == MailAttachmentKind.Message
                    ? (named, ".md")
                    : (Path.GetFileNameWithoutExtension(named), Path.GetExtension(named));
                return new AttachedFile(
                    Enumerable.Range(1, attachments.Count)
                        .Select(n => $"{Cut(stem, StemBytes)}{(n == 1 ? "" : $" ({n})")}{Cut(ending, EndingBytes)}")
                        .First(taken.Add),
                    attachment);
            })
        ];
    }

    // The rules as the files of rules/, by the names they have, a second of one name by its number.
    public static IReadOnlyList<(string File, MailRule It)> Rules(IReadOnlyList<MailRule> rules)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. rules.Select(rule => (
                Enumerable.Range(1, rules.Count)
                    .Select(n => $"{Cut(rule.Name.Trim() is { Length: > 0 } name ? FolderSegment(name) : "rule", StemBytes)}{(n == 1 ? "" : $" ({n})")}{RuleEnding}")
                    .First(taken.Add),
                rule))
        ];
    }

    // Somebody else's words, made a stretch of a file name: nothing a path or a glob reads, nothing unseen that could turn
    // the rest round, and no `~`, which is the key's.
    private static string Plain(string words) => string.Join(' ', string.Concat(words.EnumerateRunes().Select(rune =>
            rune.Value is '/' or '\\' or '*' or '?' or '{' or '}' or '~'
            || Rune.IsControl(rune) || Rune.IsWhiteSpace(rune) ? " "
            : Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.OtherNotAssigned ? ""
            : rune.ToString()))
        .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string Cut(string words, int bytes)
    {
        if (Encoding.UTF8.GetByteCount(words) <= bytes)
        {
            return words;
        }

        const string ellipsis = "…";
        var room = bytes - Encoding.UTF8.GetByteCount(ellipsis);
        var kept = new StringBuilder();
        foreach (var rune in words.EnumerateRunes())
        {
            if ((room -= rune.Utf8SequenceLength) < 0)
            {
                break;
            }

            kept.Append(rune);
        }

        return kept.ToString().TrimEnd() + ellipsis;
    }
}

// Name is one segment of a path, and no two of a message's are the same.
public sealed record AttachedFile(string Name, MailAttachment It)
{
    public override string ToString() => $"{nameof(AttachedFile)} {{ It = {It} }}";
}
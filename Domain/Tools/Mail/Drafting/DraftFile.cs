using System.Text;
using System.Text.RegularExpressions;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Mail;
using NetAddress = System.Net.Mail.MailAddress;

namespace Domain.Tools.Mail.Drafting;

// A draft as its draft.md: whom it goes to, what about and what it answers between two lines of `---`, and its text in
// Markdown under them. A header left out is null, which is not one left empty.
public sealed partial record DraftFile
{
    public const string Name = "draft.md";

    public const string Example = """
        ---
        to: Ana García <ana@example.com>, luis@example.com
        cc:
        subject: Thursday
        ---

        Hi Ana,

        Thursday works.
        """;

    private const string Fence = "---";
    private const string ReplyTo = "reply_to";
    private const string ReplyToAll = "reply_to_all";

    public IReadOnlyList<MailAddress>? To { get; init; }
    public IReadOnlyList<MailAddress>? Cc { get; init; }
    public IReadOnlyList<MailAddress>? Bcc { get; init; }
    public string? Subject { get; init; }

    // The number of the message it answers, and whether everybody who got that one gets this.
    public int? Answers { get; init; }
    public bool ToAll { get; init; }

    public string Text { get; init; } = "";

    public override string ToString() => nameof(DraftFile);

    [GeneratedRegex(@"^\s*-\s+(.*)$")]
    private static partial Regex Listed();

    [GeneratedRegex(@"^\s*([A-Za-z][\w-]*)\s*:(.*)$")]
    private static partial Regex Header();

    public string Write()
    {
        var written = new StringBuilder();
        written.Append(Fence).Append('\n');
        foreach (var (name, value) in new (string, string?)[]
                 {
                     ("to", Written(To ?? [])), ("cc", Cc is { Count: > 0 } cc ? Written(cc) : null),
                     ("bcc", Bcc is { Count: > 0 } bcc ? Written(bcc) : null), ("subject", IsQuoted(Subject ?? "") ? $"\"{Subject}\"" : Subject),
                     (ReplyTo, Answers is { } number ? MailNames.KeyOf(number) : null)
                 }.Where(header => header.Item2 is not null))
        {
            written.Append($"{name}: {value}".TrimEnd()).Append('\n');
        }

        written.Append(Fence).Append('\n');
        return (Text.Length == 0 ? written : written.Append('\n').Append(Text).Append('\n')).ToString();
    }

    public static FsResult<DraftFile> Parse(string content)
    {
        var lines = content.TrimStart('\uFEFF').ReplaceLineEndings("\n").TrimStart('\n', ' ').Split('\n');
        var end = Array.FindIndex(lines, 1, line => line.TrimEnd() == Fence);
        if (lines[0].TrimEnd() != Fence || end < 0)
        {
            return Refused($"A {Name} begins with its headers between two lines of {Fence}, and its text comes after them.");
        }

        var headers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? last = null;
        foreach (var line in lines[1..end].Where(line => line.Trim().Length > 0))
        {
            if (last is not null && Listed().Match(line) is { Success: true } item)
            {
                last.Add(item.Groups[1].Value.Trim());
            }
            else if (Header().Match(line) is { Success: true } header)
            {
                last = headers[header.Groups[1].Value] = [header.Groups[2].Value.Trim()];
            }
            else
            {
                return Refused($"'{line.Trim()}' is no header: each is `name: value`, on a line of its own.");
            }
        }

        return Of(headers, string.Join('\n', lines[(end + 1)..]).Trim('\n', ' ', '\t'));
    }

    private static FsResult<DraftFile> Of(Dictionary<string, List<string>> headers, string text)
    {
        if (headers.Keys.FirstOrDefault(name =>
                name.ToLowerInvariant() is not ("to" or "cc" or "bcc" or "subject" or ReplyTo or ReplyToAll)) is { } unknown)
        {
            return Refused($"A draft has no '{unknown}'. It has to, cc, bcc, subject, and {ReplyTo} or {ReplyToAll} for one that answers a message; "
                           + "files are copied into its attachments/.");
        }

        var people = new Dictionary<string, IReadOnlyList<MailAddress>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "to", "cc", "bcc" }.Where(headers.ContainsKey))
        {
            var said = headers[name].SelectMany(Apart).ToList();
            if (said.FirstOrDefault(one => AddressOf(one) is null) is { } wrong)
            {
                return Refused($"'{wrong}' in {name} is no address.", "Write name@example.com or Name <name@example.com>. The address of somebody "
                    + "who wrote before is from_address in messages: ask for it with query.");
            }

            people[name] = [.. said.Select(one => AddressOf(one)!).DistinctBy(one => one.Address, StringComparer.OrdinalIgnoreCase)];
        }

        if (headers.ContainsKey(ReplyTo) && headers.ContainsKey(ReplyToAll))
        {
            return Refused($"A draft answers one message, with {ReplyTo} or with {ReplyToAll}.");
        }

        var (answers, toAll) = headers.TryGetValue(ReplyToAll, out var all) ? (string.Concat(all), true)
            : (headers.TryGetValue(ReplyTo, out var one) ? string.Concat(one) : "", false);
        var number = answers.Trim('"', '\'', '/').Split('/').Select(MailNames.NumberIn).LastOrDefault(found => found is not null);
        return answers.Length > 0 && number is null
            ? Refused($"'{answers}' names no message: it is a message's key, as ~k3f9, or the path of its directory.")
            : new FsResult<DraftFile>.Ok(new DraftFile
            {
                To = people.GetValueOrDefault("to"),
                Cc = people.GetValueOrDefault("cc"),
                Bcc = people.GetValueOrDefault("bcc"),
                Subject = headers.TryGetValue("subject", out var subject) ? Unquoted(string.Join(' ', subject)) : null,
                Answers = number,
                ToAll = toAll,
                Text = text
            });
    }

    private static FsResult<DraftFile> Refused(string message, string? hint = null) =>
        FsError.Fail<DraftFile>(ToolError.Codes.InvalidArgument, message, hint ?? $"As:\n{Example}");

    // As mail writes several: parted by a comma or a semicolon that stands in no name's quotes, or a list in brackets.
    private static IEnumerable<string> Apart(string written)
    {
        var list = written is ['[', .., ']'] ? written[1..^1] : written;
        var inQuotes = false;
        var from = 0;
        for (var at = 0; at <= list.Length; at++)
        {
            if (at < list.Length && list[at] == '"')
            {
                inQuotes = !inQuotes;
            }

            if (at == list.Length || !inQuotes && list[at] is ',' or ';')
            {
                if (list[from..at].Trim() is { Length: > 0 } one)
                {
                    yield return one;
                }

                from = at + 1;
            }
        }
    }

    // Outlook takes any words for an address and says nothing, so what is none is told here.
    private static MailAddress? AddressOf(string written) =>
        NetAddress.TryCreate(IsQuoted(written) ? Unquoted(written) : written, out var address)
        && address.Host.Trim('.').Contains('.') && !address.Address.Any(char.IsWhiteSpace)
        // `ana garcia@example.com` is no name and address, but one address with a blank in it.
        && (address.DisplayName.Length == 0 || written.Contains('<'))
        && Uri.CheckHostName(address.Host) == UriHostNameType.Dns
            ? new MailAddress(address.DisplayName, address.Address)
            : null;

    public static string Written(IReadOnlyList<MailAddress> addresses) => string.Join(", ", addresses.Select(address =>
        address.Name.Length == 0 || address.Name.Equals(address.Address, StringComparison.OrdinalIgnoreCase) ? address.Address
        : address.Name.AsSpan().ContainsAny(",;<>\"@()[]:\\") ? $"\"{address.Name.Replace("\\", "").Replace("\"", "'")}\" <{address.Address}>"
        : $"{address.Name} <{address.Address}>"));

    private static bool IsQuoted(string value) => value is ['"', .., '"'] or ['\'', .., '\''];

    private static string Unquoted(string value) => IsQuoted(value) ? value[1..^1] : value;
}
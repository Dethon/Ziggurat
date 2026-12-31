using System.Text.RegularExpressions;

namespace Domain.Tools.Mail.Reading;

// A link as the text of a message writes one.
public static partial class MailLinks
{
    // Past this a link is mostly its tracking, and a newsletter's would be most of its text.
    private const int Longest = 120;

    // `name` is empty for an address by itself, or named by itself.
    public static string Replace(string text, Func<Link, string> written) => Links().Replace(text, match =>
    {
        var bare = match.Groups["bare"];
        var name = match.Groups["name"].Value;
        return written(new Link(
            match.Value, IsAddress(name) ? "" : name, bare.Success ? bare.Value : match.Groups["address"].Value, match.Index));
    });

    // The long ones told by where they lead and a number, and what each number is, whole.
    public static (string Text, IReadOnlyList<string> Long) Shorten(string text)
    {
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        var shortened = Replace(text, link =>
        {
            if (link.Address.Length <= Longest)
            {
                return link.Name.Length == 0 ? link.Address : link.Written;
            }

            numbers.TryAdd(link.Address, numbers.Count + 1);
            var told = $"(link {numbers[link.Address]}{(HostOf(link.Address) is { Length: > 0 } host ? $" at {host}" : "")})";
            return link.Name.Length == 0 ? told : $"[{link.Name}]{told}";
        });
        return (shortened, [.. numbers.OrderBy(number => number.Value).Select(number => number.Key)]);
    }

    private static bool IsAddress(string name) => name.Trim() is var said && !said.Contains(' ')
        && (said.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || said.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    // As it is looked up, so letters that only look like a known site's do not pass for them.
    private static string? HostOf(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.IdnHost : null;

    // Its name holds brackets of its own at most once deep, and the full stop after an address is the sentence's.
    [GeneratedRegex(@"\[(?<name>(?:[^\[\]]|\[[^\[\]]*\])*)\]\((?<address>[^()\s]+)\)|(?<bare>https?://[^\s<>()\[\]""]*[^\s<>()\[\]"".,;:!?'*])", RegexOptions.IgnoreCase)]
    private static partial Regex Links();

    public readonly record struct Link(string Written, string Name, string Address, int At);
}
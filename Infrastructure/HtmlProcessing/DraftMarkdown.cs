using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Infrastructure.HtmlProcessing;

// What DraftHtml drew, as the Markdown it was drawn from. Words that Markdown would read as marks are escaped only where the
// text is drawn otherwise without it, so what was written plainly is read back plainly.
internal sealed partial class DraftMarkdown
{
    private static readonly HashSet<string> _blocks = new(StringComparer.Ordinal)
    {
        "p", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "blockquote", "pre", "hr", "table"
    };

    private static readonly HashSet<string> _others = new(StringComparer.Ordinal)
    {
        "li", "thead", "tbody", "tr", "th", "td", "strong", "b", "em", "i", "del", "s", "strike", "code", "a", "br"
    };

    private readonly bool _escapes;

    private DraftMarkdown(bool escapes) => _escapes = escapes;

    [GeneratedRegex(@"[ \t\r\n\f]+")]
    private static partial Regex Blanks();

    [GeneratedRegex(" *\n *")]
    private static partial Regex AroundABreak();

    [GeneratedRegex(@"[\\`*_{}\[\]<>#|~]|&(?=#?\w+;)|(?<=^ ?)[-+=](?=\s|[-=])|(?<=^ ?\d{1,9})[.)](?=\s)", RegexOptions.Multiline)]
    private static partial Regex ReadAsMarks();

    [GeneratedRegex("`+")]
    private static partial Regex Ticks();

    [GeneratedRegex("text-align: *(left|center|right)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Aligned();

    // Null where it holds something Markdown does not say.
    public static string? Of(IElement own, Func<string, IElement> drawn)
    {
        if (own.QuerySelectorAll("*").Any(element => !_blocks.Contains(element.LocalName) && !_others.Contains(element.LocalName)))
        {
            return null;
        }

        var escaped = new DraftMarkdown(escapes: true);
        var plain = new DraftMarkdown(escapes: false).Blocks(own);
        var whole = escaped.Blocks(own);
        return escaped.Blocks(drawn(plain)) == whole ? plain : whole;
    }

    private string Blocks(INode parent, string between = "\n\n")
    {
        var blocks = new List<string>();
        var words = new List<INode>();
        foreach (var child in parent.ChildNodes)
        {
            if (child is IElement element && _blocks.Contains(element.LocalName))
            {
                blocks.Add(Inline(words));
                blocks.Add(Block(element));
                words.Clear();
            }
            else
            {
                words.Add(child);
            }
        }

        return string.Join(between, blocks.Append(Inline(words)).Where(block => block.Length > 0));
    }

    private string Block(IElement block) => block.LocalName switch
    {
        ['h', >= '1' and <= '6'] and var heading => $"{new string('#', heading[1] - '0')} {Inline(block.ChildNodes).Replace('\n', ' ')}",
        "ul" or "ol" => List(block),
        "blockquote" => string.Join('\n', Blocks(block).Split('\n').Select(line => $"> {line}".TrimEnd())),
        "pre" => Code(block),
        "hr" => "---",
        "table" => Table(block),
        _ => Inline(block.ChildNodes)
    };

    private string List(IElement list)
    {
        // Two lists of one kind with nothing between them would be read as one.
        var isSecond = false;
        for (var before = list.PreviousElementSibling; before?.LocalName == list.LocalName; before = before.PreviousElementSibling)
        {
            isSecond = !isSecond;
        }

        var isLoose = list.Children.Any(item => item.Children.Any(child => child.LocalName == "p"));
        var first = int.TryParse(list.GetAttribute("start"), CultureInfo.InvariantCulture, out var start) ? start : 1;
        var items = list.Children.Where(item => item.LocalName == "li").Select((item, at) =>
        {
            var mark = list.LocalName == "ol"
                ? string.Create(CultureInfo.InvariantCulture, $"{first + at}{(isSecond ? ')' : '.')} ")
                : isSecond ? "* " : "- ";
            var lines = Blocks(item, isLoose ? "\n\n" : "\n").Split('\n');
            return string.Join('\n', lines.Select((line, n) =>
                (n == 0 ? mark + line : line.Length == 0 ? "" : new string(' ', mark.Length) + line).TrimEnd()));
        });
        return string.Join(isLoose ? "\n\n" : "\n", items);
    }

    private static string Code(IElement block)
    {
        var code = block.TextContent.ReplaceLineEndings("\n").TrimEnd('\n');
        var fence = new string('`', Math.Max(3, LongestTicks(code) + 1));
        var language = block.QuerySelector("code")?.ClassList.FirstOrDefault(name => name.StartsWith("language-", StringComparison.Ordinal));
        return $"{fence}{language?["language-".Length..]}\n{code}\n{fence}";
    }

    private string Table(IElement table)
    {
        var rows = table.QuerySelectorAll("tr").Select(row => row.Children.ToList()).Where(row => row.Count > 0).ToList();
        if (rows.Count == 0)
        {
            return "";
        }

        var rule = rows[0].Select(cell => Aligned().Match(cell.GetAttribute("style") ?? "").Groups[1].Value.ToLowerInvariant() switch
        {
            "left" => ":---",
            "center" => ":---:",
            "right" => "---:",
            _ => "---"
        });
        var written = rows.Select(row => Row(row.Select(cell => Inline(cell.ChildNodes).Replace('\n', ' ') is var said && _escapes
            ? said
            : said.Replace("|", "\\|")))).ToList();
        return string.Join('\n', [written[0], Row(rule), .. written[1..]]);
    }

    private static string Row(IEnumerable<string> cells) => $"| {string.Join(" | ", cells)} |";

    private string Inline(IEnumerable<INode> nodes) => AroundABreak().Replace(string.Concat(nodes.Select(Inline)), "\n").Trim();

    private string Inline(INode node) => node switch
    {
        IText words => Text(Blanks().Replace(words.Data, " ")),
        IElement { LocalName: "br" } => "\n",
        IElement { LocalName: "strong" or "b" } strong => Marked("**", strong),
        IElement { LocalName: "em" or "i" } stressed => Marked("*", stressed),
        IElement { LocalName: "del" or "s" or "strike" } struck => Marked("~~", struck),
        IElement { LocalName: "code" } code => Ticked(code.TextContent),
        IElement { LocalName: "a" } link => Link(link),
        IElement other => string.Concat(other.ChildNodes.Select(Inline)),
        _ => ""
    };

    private string Text(string words) => _escapes ? ReadAsMarks().Replace(words, mark => $"\\{mark.Value}") : words;

    // Its marks close only against a word, so the blanks at its ends stand outside them.
    private string Marked(string mark, IElement element)
    {
        var said = string.Concat(element.ChildNodes.Select(Inline));
        var words = said.Trim();
        return words.Length == 0 ? said : $"{(said[0] is ' ' or '\n' ? said[..1] : "")}{mark}{words}{mark}{(said[^1] is ' ' or '\n' ? said[^1..] : "")}";
    }

    private static string Ticked(string code)
    {
        var ticks = new string('`', LongestTicks(code) + 1);
        var room = code.StartsWith('`') || code.EndsWith('`') ? " " : "";
        return $"{ticks}{room}{code}{room}{ticks}";
    }

    private static int LongestTicks(string code) => Ticks().Matches(code).Select(run => run.Length).DefaultIfEmpty(0).Max();

    // One that is its own name is written alone, as it was.
    private string Link(IElement link)
    {
        var (address, name) = (link.GetAttribute("href") ?? "", Blanks().Replace(link.TextContent, " ").Trim());
        return address.Length == 0 ? string.Concat(link.ChildNodes.Select(Inline))
            : IsNamedByItself(address, name) ? name.StartsWith("www.", StringComparison.OrdinalIgnoreCase) || LeadsByItself(name) ? name : $"<{name}>"
            : $"[{string.Concat(link.ChildNodes.Select(Inline)).Trim()}]({(address.AsSpan().ContainsAny(" ()") ? $"<{address}>" : address)})";
    }

    private static bool LeadsByItself(string name) => name.StartsWith("http", StringComparison.OrdinalIgnoreCase);

    // An address is written back with its accents escaped, or a `/` at its end.
    private static bool IsNamedByItself(string address, string name)
    {
        var said = Uri.UnescapeDataString(address).TrimEnd('/');
        return new[] { name, $"http://{name}", $"mailto:{name}" }.Any(written =>
            Uri.UnescapeDataString(written).TrimEnd('/').Equals(said, StringComparison.OrdinalIgnoreCase));
    }
}
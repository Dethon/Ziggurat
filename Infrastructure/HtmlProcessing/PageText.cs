using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;

namespace Infrastructure.HtmlProcessing;

// Any part of a page as text, the part itself and what is in it: one walk whether the part is the whole page, a cell
// that must stay on its row's line, or a link's name. A picture is listed where it sits and a link keeps its address
// in all of them but two: a name, whose pictures its owner lists after it, and a block of code, which is as it was
// written, with its pictures after it.
internal sealed class PageText
{
    private enum Shape
    {
        Page,
        Cell,
        Name
    }

    private readonly Shape _shape;
    private readonly SpacedText _text;
    private int _listDepth;
    private bool _inHeading;

    private PageText(Shape shape)
    {
        _shape = shape;
        _text = new SpacedText(shape switch
        {
            Shape.Page => gap => gap switch
            {
                Gap.None => "",
                Gap.Space => " ",
                Gap.Line => "\n",
                Gap.HardLine => "  \n",
                _ => "\n\n"
            },
            Shape.Cell => gap => gap switch { Gap.None => "", Gap.Space => " ", _ => "<br>" },
            _ => gap => gap == Gap.None ? "" : " "
        });
    }

    // Its hidden parts still to be spelled, once it stands in the whole that is read (ReadText.Spell). What hides
    // it may be around it.
    public static string Of(INode part)
    {
        var read = new PageText(Shape.Page);
        var marked = part.Ancestors<IElement>().FirstOrDefault(around => PageMarks.IsHidden(around) is not null);
        read._text.Hiding(marked is not null && PageMarks.IsHidden(marked) is true, () => read.Read(part));
        return read._text.ToString();
    }

    private static PageText ReadWithin(INode part, Shape shape)
    {
        var read = new PageText(shape);
        read.ReadWithin(part);
        return read;
    }

    private void ReadWithin(INode node)
    {
        foreach (var child in node.ChildNodes)
        {
            Read(child);
        }
    }

    private void Read(INode node)
    {
        switch (node)
        {
            case IText words:
                _text.Words(words.Data);
                break;
            case IElement element when PageMarks.IsHidden(element) is { } hidden:
                _text.Hiding(hidden, () => ReadApart(element));
                break;
            case IElement element:
                ReadApart(element);
                break;
        }
    }

    // As the page's styles set it apart, beside what its own kind does.
    private void ReadApart(IElement element)
    {
        var (before, after) = PageMarks.GapsAround(element);
        _text.Leave(OnItsLine(before));
        ReadAsWhatItIs(element);
        _text.Leave(OnItsLine(after));
    }

    // A heading is one line, however its words are laid out.
    private Gap OnItsLine(Gap gap) => _inHeading && gap > Gap.Space ? Gap.Space : gap;

    private void ReadAsWhatItIs(IElement part)
    {
        switch (part)
        {
            // A button is not a link: it has no address to write, and rendered as its bare text a row of them reads
            // as a list of names — a model then composes the urls it cannot see. Marked, the text says it is
            // something to click, through a snapshot's ref.
            case IHtmlButtonElement button:
                ReadNamed(button, name => $"[button: {name}]", breaksItsLine: false);
                break;
            case IHtmlAnchorElement link when link.GetAttribute("href") is { Length: > 0 }:
                ReadLink(link, name => $"[{name}]", breaksItsLine: true);
                break;
            case IHtmlAnchorElement link:
                ReadNamed(link, name => name, breaksItsLine: true);
                break;
            // An entry, not a markdown image: the model reaches the picture by ref through the session that listed
            // it, and the address it would otherwise carry costs context on every browse to buy nothing.
            case IHtmlImageElement picture:
                List(picture);
                break;
            default:
                ReadByTag(part);
                break;
        }
    }

    // Named by its words on one line, whatever it is made of, and its pictures after it: they have no part in a
    // name, and a catalogue links its photos far more often than not. A block in a link breaks the line around it; a
    // button keeps what is in it to itself.
    private void ReadNamed(IElement element, Func<string, string> write, bool breaksItsLine, Action? nameless = null)
    {
        var name = ReadWithin(element, Shape.Name)._text;
        _text.Leave(breaksItsLine ? name.Before : Gap.None);
        if (name.IsEmpty && nameless is not null)
        {
            nameless();
        }
        else
        {
            _text.Piece(_shape == Shape.Name || name.IsEmpty ? name.ToString() : write(name.ToString()));
            PicturesOf(element).ForEach(List);
        }

        _text.Leave(breaksItsLine ? name.After : Gap.None);
    }

    // With no words of its own, it is told by what it says of itself, or by its picture: its address is the page's
    // to give either way.
    private void ReadLink(IHtmlAnchorElement link, Func<string, string> writeName, bool breaksItsLine)
    {
        var address = $"({link.GetAttribute("href")})";
        ReadNamed(link, write, breaksItsLine, () =>
        {
            var pictures = PicturesOf(link);
            var said = LinkName.SaidOf(link);
            var shown = _shape == Shape.Name ? null : pictures.FirstOrDefault(picture => PageImageEntry.EntryFor(picture) is not null);
            if (shown is not null && (said is null || said.Equals(PageImageEntry.LabelFor(shown), StringComparison.OrdinalIgnoreCase)))
            {
                List(shown, address);
                pictures.Where(picture => picture != shown).ToList().ForEach(List);
                return;
            }

            if ((said ?? LinkName.PicturedOf(link)) is { } name)
            {
                _text.Piece(_shape == Shape.Name ? name : write(name));
            }

            pictures.ForEach(List);
        });

        string write(string name) => writeName(name) + address;
    }

    private static List<IHtmlImageElement> PicturesOf(IElement element) =>
        element.QuerySelectorAll("img").OfType<IHtmlImageElement>().ToList();

    private void List(IHtmlImageElement picture) => List(picture, address: "");

    private void List(IHtmlImageElement picture, string address)
    {
        if (_shape != Shape.Name && PageImageEntry.EntryFor(picture) is { } entry)
        {
            _text.Leave(Gap.Space);
            _text.Piece(entry + address);
            _text.Leave(Gap.Space);
        }
    }

    private void ReadByTag(IElement element)
    {
        switch (element.TagName.ToUpperInvariant())
        {
            case "SCRIPT" or "STYLE" or "NOSCRIPT":
                break;
            case ['H', >= '1' and <= '6'] heading:
                Apart(Gap.Paragraph, () => ReadHeading(_shape == Shape.Page ? new string('#', heading[1] - '0') + " " : "", element));
                break;
            case "P" or "DIV" or "ARTICLE" or "SECTION" or "MAIN" or "ASIDE" or "HEADER" or "FOOTER" or "NAV" or "FORM"
                or "FIELDSET" or "LEGEND" or "ADDRESS" or "DETAILS" or "SUMMARY" or "DIALOG" or "HGROUP" or "SEARCH"
                or "CENTER" or "CAPTION":
                Apart(Gap.Paragraph, () => ReadWithin(element));
                break;
            case "BR":
                _text.BreakLine();
                break;
            case "HR":
                Apart(Gap.Paragraph, () => _text.Piece(_shape == Shape.Page ? "---" : ""));
                break;
            case "STRONG" or "B":
                Marked("**", element);
                break;
            case "EM" or "I":
                Marked("*", element);
                break;
            case "CODE":
                ReadCode(element);
                break;
            case "PRE":
                WriteLines(element, LinesOf(element));
                break;
            case "BLOCKQUOTE":
                Apart(Gap.Paragraph, () => ReadQuote(element));
                break;
            case "UL" or "OL" or "MENU":
                Apart(Gap.Line, () => ReadList(element));
                _text.Leave(_listDepth == 0 ? Gap.Paragraph : Gap.Line);
                break;
            case "LI":
                var bullet = element.ParentElement?.TagName == "OL" ? "1. " : "- ";
                Apart(Gap.Line, () => Line(new string(' ', Math.Max(0, _listDepth - 1) * 2) + bullet, element));
                break;
            case "DL":
                Apart(Gap.Line, () => ReadWithin(element));
                _text.Leave(Gap.Paragraph);
                break;
            case "DT":
                Apart(Gap.Line, () => Marked("**", element));
                break;
            case "DD":
                Apart(Gap.Line, () => Line(": ", element));
                break;
            case "FIGCAPTION":
                Apart(Gap.Line, () => Marked("*", element));
                break;
            case "OPTION":
                Apart(Gap.Space, () => ReadWithin(element));
                break;
            case "TABLE":
                Apart(Gap.Paragraph, () => ReadTable(element));
                break;
            case "TR":
                Apart(Gap.Line, () => _text.Piece(Row(CellsOf(element))));
                break;
            default:
                ReadWithin(element);
                break;
        }
    }

    private void Apart(Gap gap, Action write)
    {
        _text.Leave(gap);
        write();
        _text.Leave(gap);
    }

    private void Line(string prefix, IElement element)
    {
        _text.BeginLine(_shape == Shape.Name ? "" : prefix);
        ReadWithin(element);
        _text.EndLine();
    }

    private void ReadHeading(string prefix, IElement heading)
    {
        _inHeading = true;
        Line(prefix, heading);
        _inHeading = false;
    }

    private void Marked(string mark, IElement element)
    {
        if (_shape == Shape.Page)
        {
            _text.Mark(mark, () => ReadWithin(element));
        }
        else
        {
            ReadWithin(element);
        }
    }

    private void ReadList(IElement list)
    {
        _listDepth++;
        ReadWithin(list);
        _listDepth--;
    }

    private void ReadQuote(IElement quote)
    {
        if (_shape != Shape.Page)
        {
            ReadWithin(quote);
        }
        else if (ReadWithin(quote, Shape.Page)._text is { IsEmpty: false } said)
        {
            _text.Piece("> " + said.ToString().Replace("\n", "\n> ").Replace("\n> \n", "\n>\n"));
        }
    }

    // Shown over several lines, it is a block of code that says so by its line breaks alone.
    private void ReadCode(IElement code)
    {
        if (code.QuerySelector($"br, div, p, [{PageMarks.Apart}={PageMarks.Line}]") is not null
            && LinesOf(code) is var lines && lines.Contains('\n'))
        {
            WriteLines(code, lines);
            return;
        }

        var words = new StringBuilder();
        ReadCodeIn(code, words);
        WriteCode(words);
    }

    // The code around a link, a picture or a hidden part is marked apart from it: nothing within the marks is read as
    // any of them.
    private void ReadCodeIn(IElement code, StringBuilder words)
    {
        foreach (var child in code.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    words.Append(text.Data);
                    break;
                case IElement element:
                    var (before, after) = PageMarks.GapsAround(element);
                    words.Append(before == Gap.None ? "" : " ");
                    if (PageMarks.IsHidden(element) is { } hidden && hidden != _text.Hides)
                    {
                        WriteCode(words);
                        _text.Hiding(hidden, () =>
                        {
                            ReadPartOfCode(element, words);
                            WriteCode(words);
                        });
                    }
                    else
                    {
                        ReadPartOfCode(element, words);
                    }

                    words.Append(after == Gap.None ? "" : " ");
                    break;
            }
        }
    }

    private void ReadPartOfCode(IElement part, StringBuilder words)
    {
        switch (part)
        {
            case IHtmlAnchorElement link when link.HasAttribute("href"):
                WriteCode(words);
                ReadLink(link, name => $"[`{name}`]", breaksItsLine: false);
                break;
            case IHtmlImageElement picture:
                WriteCode(words);
                List(picture);
                break;
            default:
                ReadCodeIn(part, words);
                break;
        }
    }

    private void WriteCode(StringBuilder words)
    {
        var code = new SpacedText(gap => gap == Gap.None ? "" : " ");
        code.Words(words.ToString());
        words.Clear();
        _text.Leave(code.Before);
        _text.Piece(_shape == Shape.Name || code.IsEmpty ? code.ToString() : $"`{code}`");
        _text.Leave(code.After);
    }

    private void WriteLines(IElement code, string lines)
    {
        switch (_shape)
        {
            case Shape.Page when lines.Trim().Length > 0:
                Apart(Gap.Paragraph, () => _text.Piece($"```\n{lines}\n```"));
                break;
            case Shape.Cell:
                Apart(Gap.Line, () => _text.Piece(lines.Trim()));
                break;
            case Shape.Name:
                Apart(Gap.Space, () => _text.Words(lines));
                break;
        }

        PicturesOf(code).ForEach(List);
    }

    private string LinesOf(IElement code)
    {
        var lines = new CodeText();
        ReadLinesIn(code, lines, _text.Hides);
        return lines.ToString();
    }

    private static void ReadLinesIn(INode code, CodeText lines, bool hiding)
    {
        foreach (var child in code.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    lines.Write(text.Data);
                    break;
                case IElement { TagName: "BR" }:
                    lines.BreakLine();
                    break;
                // A button to copy it is none of it.
                case IHtmlButtonElement:
                    break;
                case IElement element:
                    var hidden = PageMarks.IsHidden(element) ?? hiding;
                    var (before, after) = GapsInCode(element);
                    lines.Apart(before, after, () =>
                    {
                        if (hidden == hiding)
                        {
                            ReadLinesIn(element, lines, hidden);
                        }
                        else
                        {
                            lines.Hiding(hidden, () => ReadLinesIn(element, lines, hidden));
                        }
                    });
                    break;
            }
        }
    }

    // Lines are told by a block of their own as often as by the text, and those beside other lines cannot be read there.
    private static (Gap Before, Gap After) GapsInCode(IElement element)
    {
        var isMarked = element.HasAttribute(PageMarks.Apart);
        var isLines = isMarked
            ? element.GetAttribute(PageMarks.Apart) == PageMarks.Space && element.TextContent.Trim().Contains('\n')
            : element.TagName is "DIV" or "P" or "LI" or "TR";
        return isLines ? (Gap.Line, Gap.Line) : PageMarks.GapsAround(element);
    }

    // Its own rows, and each row's own cells: a table in a cell is that cell's to read, and read again by the ones
    // around it, its pictures would repeat a ref that names exactly one.
    private void ReadTable(IElement table)
    {
        table.Children.Where(child => child.TagName == "CAPTION").ToList().ForEach(Read);
        var rows = table.QuerySelectorAll("tr").Where(row => row.Closest("table") == table)
            .Select(row => (Cells: CellsOf(row), Hidden: PageMarks.IsHidden(row) is true))
            .Where(row => row.Cells.Any(cell => cell.Length > 0)).ToList();
        if (_shape == Shape.Page && rows.Count > 0)
        {
            var under = "|" + string.Concat(rows[0].Cells.Select(_ => " --- |"));
            var lines = rows.Select(row => row.Hidden ? ReadText.Around(Row(row.Cells)) : Row(row.Cells)).ToList();
            _text.Piece(string.Join("\n", lines.Take(1).Append(under).Concat(lines.Skip(1))));
            return;
        }

        rows.ForEach(row => Apart(Gap.Line, () => _text.Piece(Row(row.Cells))));
    }

    private IReadOnlyList<string> CellsOf(IElement row) =>
        [.. row.QuerySelectorAll("th, td").Where(cell => cell.Closest("tr") == row).Select(Cell)];

    private string Cell(IElement cell)
    {
        var text = ReadWithin(cell, _shape == Shape.Name ? Shape.Name : Shape.Cell)._text.ToString()
            .Replace("\n", "<br>").Replace("|", _shape == Shape.Page ? "\\|" : "|");
        return PageMarks.IsHidden(cell) is true ? ReadText.Around(text) : text;
    }

    private string Row(IReadOnlyList<string> cells) => _shape switch
    {
        Shape.Page => cells.Any(cell => cell.Length > 0) ? $"| {string.Join(" | ", cells)} |" : "",
        Shape.Cell => string.Join(" | ", cells.Where(cell => cell.Length > 0)),
        _ => string.Join(" ", cells.Where(cell => cell.Length > 0))
    };
}
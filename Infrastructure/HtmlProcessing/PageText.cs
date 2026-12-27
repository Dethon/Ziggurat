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

    public static string Of(INode part) => Read(part, Shape.Page)._text.ToString();

    private static PageText Read(INode part, Shape shape)
    {
        var read = new PageText(shape);
        read.Read(part);
        return read;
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
            // A button is not a link: it has no address to write, and rendered as its bare text a row of them reads
            // as a list of names — a model then composes the urls it cannot see. Marked, the text says it is
            // something to click, through a snapshot's ref.
            case IHtmlButtonElement button:
                ReadNamed(button, name => $"[button: {name}]", breaksItsLine: false);
                break;
            case IHtmlAnchorElement link:
                ReadNamed(
                    link, name => link.GetAttribute("href") is { Length: > 0 } address ? $"[{name}]({address})" : name,
                    breaksItsLine: true);
                break;
            // An entry, not a markdown image: the model reaches the picture by ref through the session that listed
            // it, and the address it would otherwise carry costs context on every browse to buy nothing.
            case IHtmlImageElement picture:
                List(picture);
                break;
            case IElement element:
                Read(element);
                break;
        }
    }

    // Named by its words on one line, whatever it is made of, and its pictures after it: they have no part in a
    // name, and a catalogue links its photos far more often than not. A block in a link breaks the line around it; a
    // button keeps what is in it to itself.
    private void ReadNamed(IElement element, Func<string, string> write, bool breaksItsLine)
    {
        var name = ReadWithin(element, Shape.Name)._text;
        _text.Leave(breaksItsLine ? name.Before : Gap.None);
        _text.Piece(_shape == Shape.Name || name.IsEmpty ? name.ToString() : write(name.ToString()));
        element.QuerySelectorAll("img").OfType<IHtmlImageElement>().ToList().ForEach(List);
        _text.Leave(breaksItsLine ? name.After : Gap.None);
    }

    private void List(IHtmlImageElement picture)
    {
        if (_shape != Shape.Name && PageImageEntry.EntryFor(picture) is { } entry)
        {
            _text.Leave(Gap.Space);
            _text.Piece(entry);
            _text.Leave(Gap.Space);
        }
    }

    private void Read(IElement element)
    {
        switch (element.TagName.ToUpperInvariant())
        {
            case "SCRIPT" or "STYLE" or "NOSCRIPT":
                break;
            case ['H', >= '1' and <= '6'] heading:
                Apart(Gap.Paragraph, () => Line(_shape == Shape.Page ? new string('#', heading[1] - '0') + " " : "", element));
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
                ReadLinesOfCode(element);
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
        if (code.QuerySelector("br, div, p") is not null)
        {
            ReadLinesOfCode(code);
            return;
        }

        var words = new StringBuilder();
        ReadCodeIn(code, words);
        WriteCode(words);
    }

    // The code around a link or a picture is marked apart from it: nothing within the marks is read as either.
    private void ReadCodeIn(IElement code, StringBuilder words)
    {
        foreach (var child in code.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    words.Append(text.Data);
                    break;
                case IHtmlAnchorElement link when link.HasAttribute("href"):
                    WriteCode(words);
                    ReadNamed(link, name => $"[`{name}`]({link.GetAttribute("href")})", breaksItsLine: false);
                    break;
                case IHtmlImageElement picture:
                    WriteCode(words);
                    List(picture);
                    break;
                case IElement element:
                    ReadCodeIn(element, words);
                    break;
            }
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

    private void ReadLinesOfCode(IElement code)
    {
        var lines = new StringBuilder();
        AppendLines(code, lines);
        var text = lines.ToString().Trim('\r', '\n');
        switch (_shape)
        {
            case Shape.Page when text.Trim().Length > 0:
                Apart(Gap.Paragraph, () => _text.Piece($"```\n{text}\n```"));
                break;
            case Shape.Cell:
                Apart(Gap.Line, () => _text.Piece(text.Trim()));
                break;
            case Shape.Name:
                Apart(Gap.Space, () => _text.Words(text));
                break;
        }

        code.QuerySelectorAll("img").OfType<IHtmlImageElement>().ToList().ForEach(List);
    }

    // As it is written, its lines told by a break or by a block of their own as often as by the text.
    private static void AppendLines(INode node, StringBuilder lines)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText text:
                    lines.Append(text.Data);
                    break;
                case IElement { TagName: "BR" }:
                    lines.Append('\n');
                    break;
                // A button to copy it is none of it.
                case IHtmlButtonElement:
                    break;
                case IElement { TagName: "DIV" or "P" or "LI" or "TR" }:
                    BeginLine(lines);
                    AppendLines(child, lines);
                    BeginLine(lines);
                    break;
                default:
                    AppendLines(child, lines);
                    break;
            }
        }
    }

    private static void BeginLine(StringBuilder lines)
    {
        if (lines.Length > 0 && lines[^1] != '\n')
        {
            lines.Append('\n');
        }
    }

    // Its own rows, and each row's own cells: a table in a cell is that cell's to read, and read again by the ones
    // around it, its pictures would repeat a ref that names exactly one.
    private void ReadTable(IElement table)
    {
        table.Children.Where(child => child.TagName == "CAPTION").ToList().ForEach(Read);
        var rows = table.QuerySelectorAll("tr").Where(row => row.Closest("table") == table)
            .Select(CellsOf).Where(cells => cells.Any(cell => cell.Length > 0)).ToList();
        if (_shape == Shape.Page && rows.Count > 0)
        {
            var under = "|" + string.Concat(rows[0].Select(_ => " --- |"));
            _text.Piece(string.Join("\n", rows.Select(Row).Take(1).Append(under).Concat(rows.Skip(1).Select(Row))));
            return;
        }

        rows.ForEach(cells => Apart(Gap.Line, () => _text.Piece(Row(cells))));
    }

    private IReadOnlyList<string> CellsOf(IElement row) =>
        [.. row.QuerySelectorAll("th, td").Where(cell => cell.Closest("tr") == row).Select(Cell)];

    private string Cell(IElement cell) =>
        ReadWithin(cell, _shape == Shape.Name ? Shape.Name : Shape.Cell)._text.ToString()
            .Replace("\n", "<br>").Replace("|", _shape == Shape.Page ? "\\|" : "|");

    private string Row(IReadOnlyList<string> cells) => _shape switch
    {
        Shape.Page => cells.Any(cell => cell.Length > 0) ? $"| {string.Join(" | ", cells)} |" : "",
        Shape.Cell => string.Join(" | ", cells.Where(cell => cell.Length > 0)),
        _ => string.Join(" ", cells.Where(cell => cell.Length > 0))
    };
}
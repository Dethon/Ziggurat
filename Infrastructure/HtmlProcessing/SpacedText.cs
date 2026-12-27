using System.Text;

namespace Infrastructure.HtmlProcessing;

// What stands between two pieces of a page, from the least to the most.
internal enum Gap
{
    None,
    Space,
    Line,

    // A line broken on purpose (<br>), which markdown would otherwise run on into the next.
    HardLine,
    Paragraph
}

// Text written piece by piece, each gap decided only when the next piece comes: the widest asked for since the last
// one, whatever asked for it. So nothing opens or ends on a gap, blocks inside blocks leave one blank line, and two
// words the page shows apart are never read as one. `spell` is how a gap is written.
internal sealed class SpacedText(Func<Gap, string> spell)
{
    private readonly StringBuilder _text = new();
    private readonly List<string> _marks = [];
    private string? _prefix;
    private Gap _gap;

    // What was asked for before the first piece, which is its surroundings' to write.
    public Gap Before { get; private set; }

    public Gap After => _gap;

    public bool IsEmpty => _text.Length == 0;

    public override string ToString() => _text.ToString();

    // A line just opened by its mark ("- ") is at its start already.
    public void Leave(Gap gap)
    {
        if (_prefix is null && gap > _gap)
        {
            _gap = gap;
        }
    }

    // A second in a row leaves a line empty.
    public void BreakLine() => Leave(_gap == Gap.HardLine ? Gap.Paragraph : Gap.HardLine);

    // As a browser shows it: any run of white space is one space, and none where a line begins.
    public void Words(string words)
    {
        foreach (var letter in words)
        {
            if (char.IsWhiteSpace(letter))
            {
                Leave(Gap.Space);
                continue;
            }

            Open();
            _text.Append(letter);
        }
    }

    // Written as it is.
    public void Piece(string piece)
    {
        if (piece.Length > 0)
        {
            Open();
            _text.Append(piece);
        }
    }

    // What begins a line, written with the line's first piece and not at all if none comes. One inside another that
    // has none yet takes its place.
    public void BeginLine(string prefix) => _prefix = prefix;

    // A block in the line parts it from the next no more than the line's end does.
    public void EndLine()
    {
        if (_prefix is null && _gap > Gap.Line)
        {
            _gap = Gap.Line;
        }

        _prefix = null;
    }

    // Marks around a stretch of it, close against its words, and none around nothing.
    public void Mark(string mark, Action write)
    {
        _marks.Add(mark);
        write();
        if (_marks.Count > 0)
        {
            _marks.RemoveAt(_marks.Count - 1);
        }
        else
        {
            _text.Append(mark);
        }
    }

    private void Open()
    {
        if (_gap == Gap.None && _prefix is null && _marks.Count == 0)
        {
            return;
        }

        if (IsEmpty)
        {
            Before = _gap;
        }
        else
        {
            _text.Append(spell(_gap));
        }

        _text.Append(_prefix).AppendJoin("", _marks);
        _gap = Gap.None;
        _prefix = null;
        _marks.Clear();
    }
}
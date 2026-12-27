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
    // What is written with the next piece, before it, and whether it is of what the page hides.
    private readonly record struct Opener(string Text, bool Hidden);

    private readonly StringBuilder _text = new();
    private readonly List<Opener> _marks = [];
    private Opener? _prefix;
    private Gap _gap;

    // Whether what comes next is hidden, and whether what was last written is.
    private bool _hiding;
    private bool _hidden;

    // What was asked for before the first piece, which is its surroundings' to write.
    public Gap Before { get; private set; }

    public Gap After => _gap;

    public bool IsEmpty => _text.Length == 0;

    // Whether what is written now is of a part the page hides.
    public bool Hides => _hiding;

    // Its hidden parts still to be spelled (ReadText).
    public override string ToString()
    {
        Tell(hidden: false);
        return _text.ToString();
    }

    // To begin another, of the same part of the page.
    public void Clear()
    {
        _text.Clear();
        Before = _gap = Gap.None;
    }

    // What is written of a part the page hides, or of one it shows within such a part.
    public void Hiding(bool hiding, Action write)
    {
        var around = _hiding;
        _hiding = hiding;
        write();
        _hiding = around;
    }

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
    public void BeginLine(string prefix) => _prefix = new Opener(prefix, _hiding);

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
        _marks.Add(new Opener(mark, _hiding));
        write();
        if (_marks.Count > 0)
        {
            _marks.RemoveAt(_marks.Count - 1);
        }
        else
        {
            Tell(_hidden && _hiding);
            _text.Append(mark);
        }
    }

    private void Open()
    {
        if (_gap == Gap.None && _prefix is null && _marks.Count == 0 && _hidden == _hiding)
        {
            return;
        }

        Tell(_hidden && _hiding);
        if (IsEmpty)
        {
            Before = _gap;
        }
        else
        {
            _text.Append(spell(_gap));
        }

        // A hidden part begins with the first that was opened in it: hidden or shown, a text is written in one order.
        foreach (var opener in _prefix is { } prefix ? _marks.Prepend(prefix) : _marks)
        {
            Tell(_hidden || (_hiding && opener.Hidden));
            _text.Append(opener.Text);
        }

        Tell(_hiding);
        _gap = Gap.None;
        _prefix = null;
        _marks.Clear();
    }

    private void Tell(bool hidden)
    {
        if (hidden != _hidden)
        {
            _ = hidden ? ReadText.Open(_text) : ReadText.Close(_text);
            _hidden = hidden;
        }
    }
}
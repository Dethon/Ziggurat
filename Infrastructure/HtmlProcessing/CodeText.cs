using System.Text;

namespace Infrastructure.HtmlProcessing;

// Lines of code, as they are written: every space and line break of theirs is kept, and what the page sets apart is
// parted only where none of those does.
internal sealed class CodeText
{
    private readonly StringBuilder _text = new();
    private char _last = '\n';
    private Gap _gap;

    // Its hidden parts still to be spelled (ReadText).
    public override string ToString() => _text.ToString().Trim('\r', '\n');

    public void Write(string words, bool isHidden)
    {
        if (words.Length == 0)
        {
            return;
        }

        // The line break written between two lines is the end of the first.
        Part(words[0]);
        _text.Append(isHidden ? ReadText.Around(words) : words);
        _last = words[^1];
    }

    public void BreakLine()
    {
        Part(next: null);
        _text.Append(_last = '\n');
    }

    // A line is begun where the page begins one, and ended by what comes next.
    public void Apart(Gap before, Gap after, Action write)
    {
        Leave(before);
        if (before == Gap.Line)
        {
            Part(next: null);
        }

        write();
        Leave(after);
    }

    private void Leave(Gap gap) => _gap = gap > _gap ? gap : _gap;

    private void Part(char? next)
    {
        if (_gap == Gap.Line && _last != '\n' && next is not ('\n' or '\r'))
        {
            _text.Append(_last = '\n');
        }
        else if (_gap == Gap.Space && !char.IsWhiteSpace(_last) && next is { } letter && !char.IsWhiteSpace(letter))
        {
            _text.Append(_last = ' ');
        }

        _gap = Gap.None;
    }
}
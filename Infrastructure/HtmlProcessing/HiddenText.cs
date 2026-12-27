using System.Text;

namespace Infrastructure.HtmlProcessing;

// A text whose hidden parts are marked, "[hidden: Sold out]", and where they are in it.
internal sealed record HiddenText(string Text, IReadOnlyList<HiddenText.Part> Parts)
{
    // From the mark's first character to past its last.
    internal readonly record struct Part(int Start, int End);

    private const string Opening = "[hidden: ";
    private const string Closing = "]";

    // While a text is put together, out of names, cells and quotes read by themselves, a hidden part stands between
    // these two, which are no characters of any writing: which of them mark a part of its own is only known of the whole.
    private const char Opens = '\uFDD0';
    private const char Closes = '\uFDD1';

    public static StringBuilder Open(StringBuilder text) => text.Append(Opens);

    public static StringBuilder Close(StringBuilder text) => text.Append(Closes);

    public static string Around(string text) => string.IsNullOrWhiteSpace(text) ? text : $"{Opens}{text}{Closes}";

    // One mark for all of a part: none for a part of it, and none between two with nothing shown between them.
    public static HiddenText Spell(string built)
    {
        var text = new StringBuilder(built.Length);
        var parts = new List<Part>();
        var depth = 0;
        int? start = null;
        var blank = 0;
        foreach (var letter in built)
        {
            switch (letter)
            {
                case Opens:
                    depth++;
                    break;
                case Closes:
                    depth = Math.Max(0, depth - 1);
                    break;
                case var _ when char.IsWhiteSpace(letter):
                    text.Append(letter);
                    blank++;
                    break;
                default:
                    if (depth == 0 && start is { } opened)
                    {
                        close(opened);
                    }
                    else if (depth > 0 && start is null)
                    {
                        start = text.Length;
                        text.Append(Opening);
                    }

                    text.Append(letter);
                    blank = 0;
                    break;
            }
        }

        if (start is { } last)
        {
            close(last);
        }

        return new HiddenText(text.ToString(), parts);

        // Against its last word, before the white space that followed it.
        void close(int opened)
        {
            var end = text.Length - blank;
            text.Insert(end, Closing);
            parts.Add(new Part(opened, end + Closing.Length));
            start = null;
        }
    }
}
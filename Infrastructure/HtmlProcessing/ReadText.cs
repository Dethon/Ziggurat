using System.Text;

namespace Infrastructure.HtmlProcessing;

// What is read of a page, whole: its hidden parts marked, "[hidden: Sold out]", and any window of it.
internal sealed record ReadText(string Text, IReadOnlyList<ReadText.Part> Parts)
{
    // From the mark's first character to past its last.
    internal readonly record struct Part(int Start, int End);

    private const string Marking = "[hidden: ";
    private const string Closing = "]";

    // The mark and the first words of a hidden part, in an opening.
    private const int HiddenInOpening = 80;

    // While a text is put together, out of names, cells and quotes read by themselves, a hidden part stands between
    // these two, which are no characters of any writing: which of them mark a part of its own is only known of the whole.
    private const char Opens = '\uFDD0';
    private const char Closes = '\uFDD1';

    public static StringBuilder Open(StringBuilder text) => text.Append(Opens);

    public static StringBuilder Close(StringBuilder text) => text.Append(Closes);

    public static string Around(string text) => string.IsNullOrWhiteSpace(text) ? text : $"{Opens}{text}{Closes}";

    // As much of it from `offset` on as a window of this length takes. It is read without the others, so it is marked
    // by itself where it begins or ends within a hidden part, and such a mark counts for no position. `next` is where
    // the window after it begins, the text's end where there is none; never within a mark.
    public string Window(int offset, int maxLength, out int next)
    {
        var window = Slice(offset, maxLength, out next);
        return next == Text.Length ? window : window.TrimEnd() + "\n\n[Content truncated...]";
    }

    // How it begins, for who asked what it shows and not for a window of it: a hidden part, a closed menu before all
    // the rest, is told by its first words.
    public string Opening(int maxLength, out bool truncated)
    {
        var told = ToldByFirstWords();
        var opening = told.Slice(0, maxLength, out var next);
        truncated = next < told.Text.Length;
        return opening.TrimEnd();
    }

    public bool ShowsAnything => Shown().Any(between => !string.IsNullOrWhiteSpace(between));

    // What stands before, between and after its hidden parts.
    private IEnumerable<string> Shown() =>
        Parts.Select(part => part.End).Prepend(0)
            .Zip(Parts.Select(part => part.Start).Append(Text.Length), (from, to) => Text[from..to]);

    private ReadText ToldByFirstWords()
    {
        var text = new StringBuilder();
        var parts = new List<Part>();
        foreach (var (shown, i) in Shown().Select((shown, i) => (shown, i)))
        {
            text.Append(shown);
            if (i < Parts.Count)
            {
                var start = text.Length;
                text.Append(FirstWords(Text[Parts[i].Start..Parts[i].End]));
                parts.Add(new Part(start, text.Length));
            }
        }

        return new ReadText(text.ToString(), parts);
    }

    private static string FirstWords(string hidden)
    {
        if (hidden.Length <= HiddenInOpening)
        {
            return hidden;
        }

        var words = hidden[..WordEndBy(hidden, HiddenInOpening)];
        var partial = PageImageEntry.PartialEntryStart(words);
        return (partial < 0 ? words : words[..partial]).TrimEnd() + "…" + Closing;
    }

    private string Slice(int offset, int maxLength, out int next)
    {
        var from = Math.Min(offset, Text.Length);
        var opened = "";
        if (PartAround(from) is { } begun)
        {
            from = Math.Max(from, begun.Start + Marking.Length);
            (from, opened) = from < begun.End - Closing.Length ? (from, Marking) : (begun.End, "");
        }

        next = from + CutOf(Text[from..], maxLength);
        var closed = "";
        if (PartAround(next) is { } cut && next > cut.Start)
        {
            (next, closed) = next < cut.Start + Marking.Length ? (cut.Start, "")
                : next == cut.End - Closing.Length ? (cut.End, "")
                : (next, Closing);
        }

        return opened + Text[from..next] + closed;
    }

    // How much of a text a window of this length takes: all of it, or less than the window by the room of the note.
    private static int CutOf(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text.Length;
        }

        var targetLength = Math.Max(1, maxLength - 20);
        var truncated = text[..targetLength];

        var lastNewline = truncated.LastIndexOf('\n');
        truncated = truncated[..(lastNewline > targetLength * 0.7 ? lastNewline : WordEndBy(text, targetLength))];

        // The same backing-up the newline rule does, for the other thing a cut must not land
        // inside. A half-written entry hands the model a ref it can read and cannot use, and it
        // has no way to tell that from a ref that simply failed -- so the entry goes whole.
        if (PageImageEntry.PartialEntryStart(truncated) is var partial and >= 0)
        {
            // Backing up to the very start of the window would consume nothing, and a window that
            // consumes nothing is a page the model can never get past: it asks for the next
            // offset, is handed the same one, and loops. An entry longer than the whole window
            // goes out over its budget instead -- the cap is a safeguard, not an editor.
            truncated = partial == 0
                ? OverlongEntry(text)
                : truncated[..partial];
        }

        // Measured after the trim, so the whitespace the trim drops is re-delivered by the next
        // window instead of falling between the two. A window that trims to nothing keeps its raw
        // length: a next offset that stands still would page forever.
        var trimmed = truncated.TrimEnd();
        return trimmed.Length > 0 ? trimmed.Length : truncated.Length;
    }

    // The last place by this one where no word is cut in two, short of giving up half of the text for it.
    private static int WordEndBy(string text, int position) =>
        Enumerable.Range(0, position / 2).Select(back => position - back)
            .Where(end => !(char.IsLetterOrDigit(text[end - 1]) && char.IsLetterOrDigit(text[end])))
            .FirstOrDefault(position);

    // The entry the window opens on, whole, because a fraction of one is a ref the model cannot
    // use and nothing of it is a window that never advances. Its closing bracket ends the slice;
    // an entry that never closes is the rest of the text.
    private static string OverlongEntry(string text)
    {
        var close = text.IndexOf(']');
        return close < 0 ? text : text[..(close + 1)];
    }

    private Part? PartAround(int position) =>
        Parts.Where(part => part.Start <= position && position < part.End).Select(part => (Part?)part).FirstOrDefault();

    // One mark for all of a part: none for a part of it, and none between two with nothing shown between them.
    public static ReadText Spell(string built)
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
                // Kept from every position, and not only from what is shown: an offset is one of what was read before.
                case < ' ' and not ('\t' or '\n' or '\r'):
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
                        text.Append(Marking);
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

        return new ReadText(text.ToString(), parts);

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
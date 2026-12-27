using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Infrastructure.HtmlProcessing;

public static class HtmlConverter
{
    // Any part of a page as text (PageText), the whole of it included.
    public static string Convert(IElement? element) => element is null ? string.Empty : HiddenText.Spell(PageText.Of(element)).Text;

    public static string Convert(string html)
    {
        // Parse the string directly rather than round-tripping through a byte stream, which would
        // make AngleSharp re-decode already-decoded text per any <meta charset> and mangle accents.
        var document = new HtmlParser().ParseDocument(html);

        return Convert(document.Body ?? document.DocumentElement);
    }

    public static string Truncate(string text, int maxLength) => Truncate(text, maxLength, out _);

    // consumed: how many of text's characters the cut kept, before the trailing trim and the
    // suffix — the position the next window's offset must land on. The body's own length says
    // neither: the suffix lengthens it and the back-ups shorten it, and paging by either skips
    // or repeats real content.
    public static string Truncate(string text, int maxLength, out int consumed)
    {
        if (text.Length <= maxLength)
        {
            consumed = text.Length;
            return text;
        }

        // Ensure we have room for the truncation suffix
        var targetLength = Math.Max(0, maxLength - 20);
        if (targetLength == 0)
        {
            consumed = 0;
            return "[Content truncated...]";
        }

        var truncated = text[..Math.Min(targetLength, text.Length)];

        var lastNewline = truncated.LastIndexOf('\n');
        if (lastNewline > targetLength * 0.7)
        {
            truncated = truncated[..lastNewline];
        }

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
        consumed = trimmed.Length > 0 ? trimmed.Length : truncated.Length;
        return trimmed + "\n\n[Content truncated...]";
    }

    // The entry the window opens on, whole, because a fraction of one is a ref the model cannot
    // use and nothing of it is a window that never advances. Its closing bracket ends the slice;
    // an entry that never closes is the rest of the text.
    private static string OverlongEntry(string text)
    {
        var close = text.IndexOf(']');
        return close < 0 ? text : text[..(close + 1)];
    }
}
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Infrastructure.HtmlProcessing;

internal static class HtmlConverter
{
    // Parts of a page as text (PageText), one or many, the whole of it included.
    public static ReadText Convert(params IEnumerable<IElement> parts) =>
        ReadText.Spell(string.Join("\n\n---\n\n", parts.Select(PageText.Of)));

    public static ReadText Convert(string html)
    {
        // Parse the string directly rather than round-tripping through a byte stream, which would
        // make AngleSharp re-decode already-decoded text per any <meta charset> and mangle accents.
        var document = new HtmlParser().ParseDocument(html);

        return Convert(document.Body ?? document.DocumentElement);
    }
}
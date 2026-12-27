using AngleSharp.Dom;

namespace Infrastructure.HtmlProcessing;

// What a link with no words in it is called: an icon, a logo, a photo with a link around it.
internal static class LinkName
{
    // By what it says of itself, as it is told to whoever has the page read to them.
    public static string? SaidOf(IElement link) => OneLine(link.GetAttribute("aria-label")) ?? OneLine(LabelledBy(link));

    // By what is in it that is no word, or by the note over it.
    public static string? PicturedOf(IElement link) =>
        OneLine(string.Join(" ", link.QuerySelectorAll("img").Select(picture => picture.GetAttribute("alt"))))
        ?? OneLine(link.GetAttribute("title"));

    // Of a drawing, which is taken out of the page before it is read.
    public static string? DrawnIn(IElement drawing) =>
        OneLine(drawing.GetAttribute("aria-label")) ?? OneLine(drawing.QuerySelector("title")?.TextContent);

    private static string? LabelledBy(IElement link) =>
        link.GetAttribute("aria-labelledby") is { } ids
            ? string.Join(" ", Words(ids).Select(id => link.Owner?.GetElementById(id)?.TextContent))
            : null;

    private static string? OneLine(string? text) =>
        text is not null && Words(text) is { Length: > 0 } words ? string.Join(" ", words) : null;

    private static string[] Words(string text) => text.Split(default(char[]), StringSplitOptions.RemoveEmptyEntries);
}
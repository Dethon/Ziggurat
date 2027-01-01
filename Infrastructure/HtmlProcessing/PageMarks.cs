using AngleSharp.Dom;

namespace Infrastructure.HtmlProcessing;

// What only the live page knows of its parts, how its styles show them, written on the copy of it that is read
// (PageCopy). Never on the page.
internal static class PageMarks
{
    // On a part the page sets apart from what is beside it.
    public const string Apart = "data-ziggurat-apart";

    // On a line of its own.
    public const string Line = "line";

    // On the line it is in, after a space at each side of it, or at one.
    public const string Space = "space";
    public const string SpaceBefore = "space-before";
    public const string SpaceAfter = "space-after";

    // On each element of a part the page does not show, and with this value on one it shows within such a part.
    public const string Hidden = "data-ziggurat-hidden";
    public const string Shown = "no";

    // On a frame a person can see: what the page calls it and whose it is. Its own document is another read; the
    // text says the frame is there, so its reader knows to look in it.
    public const string Frame = "data-ziggurat-frame";

    // On what the browse's selector names on the page. A component's children are read where it draws them, and are no
    // children of its own on the copy.
    public const string Named = "data-ziggurat-named";

    // On a table that places what is in it and is none, and on each of its rows and cells: they are read as the lines and
    // the parts of a line they are seen as.
    public const string Layout = "data-ziggurat-layout";

    // Null where the mark does not say, and it is as what is around it.
    public static bool? IsHidden(IElement element) =>
        element.GetAttribute(Hidden) is { } mark ? mark != Shown : null;

    public static (Gap Before, Gap After) GapsAround(IElement element) => element.GetAttribute(Apart) switch
    {
        Line => (Gap.Line, Gap.Line),
        Space => (Gap.Space, Gap.Space),
        SpaceBefore => (Gap.Space, Gap.None),
        SpaceAfter => (Gap.None, Gap.Space),
        _ => (Gap.None, Gap.None)
    };
}
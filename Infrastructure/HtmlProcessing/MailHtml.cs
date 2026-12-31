using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Domain.Contracts;
using Domain.Tools.Mail.Reading;

namespace Infrastructure.HtmlProcessing;

// A message's HTML read as a page is, with what a live page would have said of itself worked out here: which of its words
// its styles hide, which tables only place what is in them, and what its pictures are said to show. There is no loader
// behind the parser, so no style sheet, picture or frame it names is ever asked for. The parser nests nothing more than 512
// deep, which is what lets the walks over it call themselves.
public sealed partial class MailHtml : IMailHtml
{
    // Under this many pixels nobody reads a word.
    private const double SmallestLetter = 3;

    // Two colours no further apart than this, in any of red, green and blue, are one to the eye.
    private const double SameColour = 24;

    private static readonly IRenderDevice _screen = new DefaultRenderDevice
    {
        DeviceWidth = 1280, DeviceHeight = 800, ViewPortWidth = 1280, ViewPortHeight = 800
    };

    private static readonly Colour _paper = new(255, 255, 255, 1);

    public string AsMarkdown(string html)
    {
        var context = BrowsingContext.New(Configuration.Default.WithCss().WithRenderDevice(_screen));
        using var document = context.GetService<IHtmlParser>()!.ParseDocument(html);
        if (document.Body is not { } body)
        {
            return "";
        }

        document.Descendants<IText>().ToList().ForEach(words => words.Data = UnseenText.Without(words.Data));
        DropItsOwnMarks(document);
        MarkHidden(document);
        document.QuerySelectorAll("a[href]").ToList().ForEach(WriteWholeAddress);
        document.QuerySelectorAll("img").ToList().ForEach(SayWhatItShows);
        document.QuerySelectorAll("table").Where(IsLayout).ToList().ForEach(MarkLayout);
        return HtmlConverter.Convert(body).ToString();
    }

    // What is written on a copy of a live page to tell how it was seen: a sender's own would tell it for them.
    private static void DropItsOwnMarks(IDocument document)
    {
        foreach (var element in document.All)
        {
            foreach (var mark in element.Attributes.Select(attribute => attribute.Name)
                         .Where(name => name.StartsWith("data-ziggurat-", StringComparison.OrdinalIgnoreCase)
                                        || name.StartsWith("data-img-", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                element.RemoveAttribute(mark);
            }
        }
    }

    private static void MarkHidden(IDocument document)
    {
        var styles = document.DefaultView!.GetStyleCollection(_screen);
        mark(document.DocumentElement, null, new Seen(IsGone: false, IsUnread: false, _paper));

        void mark(IElement element, ICssStyleDeclaration? around, Seen seenAround)
        {
            var style = styles.ComputeDeclarationsWithParent(element, around!);
            var seen = seenAround.In(style);
            if (seen.IsHidden != seenAround.IsHidden)
            {
                element.SetAttribute(PageMarks.Hidden, seen.IsHidden ? "" : PageMarks.Shown);
            }

            foreach (var child in element.Children)
            {
                mark(child, style, seen);
            }
        }
    }

    // Only where somebody would be taken, written so that nothing in it ends it early.
    private static void WriteWholeAddress(IElement link)
    {
        var address = Blanks().Replace(link.GetAttribute("href") ?? "", "");
        if (!Leads().IsMatch(address))
        {
            link.RemoveAttribute("href");
            return;
        }

        link.SetAttribute("href", address
            .Replace("(", "%28").Replace(")", "%29").Replace("<", "%3C").Replace(">", "%3E").Replace("[", "%5B").Replace("]", "%5D"));
    }

    // In a link it is the link's name, where that has no other.
    private static void SayWhatItShows(IElement picture)
    {
        if (picture.Closest("a[href]") is not null)
        {
            return;
        }

        var shown = Blanks().Replace(picture.GetAttribute("alt") ?? "", " ").Trim().Replace('[', '(').Replace(']', ')');
        if (shown.Length == 0)
        {
            picture.Remove();
        }
        else
        {
            picture.Replace(picture.Owner!.CreateTextNode($" [image: {shown}] "));
        }
    }

    // A message is laid out in tables, and one is only read as a table where it could be one: more than one row of several
    // cells, with nothing in a cell but words.
    private static bool IsLayout(IElement table) =>
        table.GetAttribute("role")?.ToLowerInvariant() is "presentation" or "none"
        || table.QuerySelector("table, h1, h2, h3, h4, h5, h6, ul, ol, hr, blockquote") is not null
        || RowsOf(table).Count(row => CellsOf(row).Count() > 1) < 2;

    private static void MarkLayout(IElement table)
    {
        foreach (var part in RowsOf(table).SelectMany(row => CellsOf(row).Prepend(row)).Prepend(table))
        {
            part.SetAttribute(PageMarks.Layout, "");
        }
    }

    private static IEnumerable<IElement> RowsOf(IElement table) =>
        table.QuerySelectorAll("tr").Where(row => row.Closest("table") == table);

    private static IEnumerable<IElement> CellsOf(IElement row) => row.Children.Where(cell => cell.TagName is "TD" or "TH");

    // How what is around an element leaves it. Gone is for good, whatever is in it; what is only not to be read, by its
    // colour or its size or its visibility, may hold something that is. Behind is null where a picture is, and nobody can
    // say here what it looks like.
    private sealed record Seen(bool IsGone, bool IsUnread, Colour? Behind)
    {
        public bool IsHidden => IsGone || IsUnread;

        public Seen In(ICssStyleDeclaration style)
        {
            var behind = Colour.Of(style.GetBackgroundColor()) is { Alpha: > 0 } painted ? painted.Over(Behind ?? _paper) : Behind;
            if (style.GetBackgroundImage() is { Length: > 0 } picture && picture != "none")
            {
                behind = null;
            }

            return new Seen(IsGone || Removes(style), IsUnreadable(style, behind), behind);
        }

        private static bool Removes(ICssStyleDeclaration style) =>
            style.GetDisplay() == "none"
            || Number(style.GetOpacity()) is < 0.1
            || style.GetOverflow() is "hidden" or "clip" && (Pixels(style.GetMaxHeight()) is < 2 || Pixels(style.GetHeight()) is < 2
                || Pixels(style.GetMaxWidth()) is < 2 || Pixels(style.GetWidth()) is < 2)
            || style.GetPosition() is "absolute" or "fixed" && (Pixels(style.GetLeft()) is < -500 || Pixels(style.GetTop()) is < -500)
            || Pixels(style.GetTextIndent()) is < -500;

        private static bool IsUnreadable(ICssStyleDeclaration style, Colour? behind) =>
            style.GetVisibility() is "hidden" or "collapse"
            || Pixels(style.GetFontSize()) is < SmallestLetter
            || Colour.Of(style.GetColor()) is { } written
            && (written.Alpha < 0.1 || behind is not null && written.Over(behind).IsLike(behind));

        private static double? Pixels(string? length) =>
            length is null ? null : length.EndsWith("px", StringComparison.Ordinal) ? Number(length[..^2]) : Number(length) is 0 ? 0 : null;

        private static double? Number(string? value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private sealed record Colour(double Red, double Green, double Blue, double Alpha)
    {
        // As a computed style writes one; null for none, or one it does not work out.
        public static Colour? Of(string? written)
        {
            var match = Rgba().Match(written ?? "");
            return match.Success ? new Colour(part(1), part(2), part(3), part(4)) : null;

            double part(int at) => double.Parse(match.Groups[at].Value, CultureInfo.InvariantCulture);
        }

        public Colour Over(Colour behind) => new(
            Mixed(Red, behind.Red), Mixed(Green, behind.Green), Mixed(Blue, behind.Blue), 1);

        public bool IsLike(Colour other) =>
            Math.Abs(Red - other.Red) <= SameColour && Math.Abs(Green - other.Green) <= SameColour && Math.Abs(Blue - other.Blue) <= SameColour;

        private double Mixed(double own, double behind) => own * Alpha + behind * (1 - Alpha);
    }

    [GeneratedRegex(@"^rgba\(([\d.]+), ([\d.]+), ([\d.]+), ([\d.]+)\)$")]
    private static partial Regex Rgba();

    [GeneratedRegex("^(?:https?://[^/]|mailto:|tel:)", RegexOptions.IgnoreCase)]
    private static partial Regex Leads();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blanks();
}
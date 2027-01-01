using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Domain.Contracts;
using Markdig;
using Markdig.Extensions.EmphasisExtras;

namespace Infrastructure.HtmlProcessing;

// A draft's own text stands in one element, the first of its HTML, told by its id. Whoever gets the message sees the id, so
// it says nothing of what wrote it.
public sealed partial class DraftHtml : IDraftHtml
{
    private const string OwnId = "draft-text";

    // As Outlook shows what is typed into it. Without it a message is drawn in whatever its reader's program falls back to.
    private const string Look = "font-family:Aptos,Calibri,Helvetica,sans-serif; font-size:12pt";
    private const string QuoteLook = "margin:0 0 0 6pt; padding-left:8pt; border-left:2px solid #cccccc";
    private const string TableLook = "border-collapse:collapse";
    private const string CellLook = "border:1px solid #cccccc; padding:3pt 6pt";

    // A line break is one, as in anything typed by hand: a signature is two lines. HTML is shown as it is written.
    private static readonly MarkdownPipeline _markdown = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseSoftlineBreakAsHardlineBreak()
        .UsePipeTables()
        .UseAutoLinks()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .Build();

    [GeneratedRegex("^(?:https?|mailto|tel):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadsSomewhere();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blanks();

    public string Begin(string markdown, string quoted)
    {
        using var draft = Parsed(quoted);
        // Somebody else's element of that id would be taken for the draft's own text.
        draft.QuerySelectorAll($"#{OwnId}").ToList().ForEach(theirs => theirs.RemoveAttribute("id"));
        draft.Body!.Prepend(draft.Adopt(Drawn(markdown)));
        return draft.DocumentElement.OuterHtml;
    }

    public string Rewrite(string html, string markdown)
    {
        using var draft = Parsed(html);
        var own = OwnIn(draft) ?? throw new InvalidOperationException("the draft has no text of its own to write again");
        own.Replace(draft.Adopt(Drawn(markdown)));
        return draft.DocumentElement.OuterHtml;
    }

    public DraftText Read(string html)
    {
        using var draft = Parsed(html);
        var own = OwnIn(draft);
        var written = own is null ? null : DraftMarkdown.Of(own, Drawn);
        own?.Remove();
        return new DraftText(written, Blanks().Replace(draft.Body!.TextContent, ""));
    }

    private static IHtmlDocument Parsed(string html) => new HtmlParser().ParseDocument(html);

    private static IElement? OwnIn(IHtmlDocument draft) => draft.Body?.FirstElementChild is { Id: OwnId } own ? own : null;

    private static IElement Drawn(string markdown)
    {
        var page = Parsed($"<div id=\"{OwnId}\">{Markdown.ToHtml(markdown, _markdown)}</div>");
        var own = page.Body!.FirstElementChild!;
        own.SetAttribute("style", Look);
        // A picture somewhere else would tell that place who read the message and when, and one beside the draft is no
        // address at all: what is left is a link, or its words.
        foreach (var picture in own.QuerySelectorAll("img").ToList())
        {
            var link = page.CreateElement("a");
            link.SetAttribute("href", picture.GetAttribute("src"));
            link.TextContent = picture.GetAttribute("alt") is { Length: > 0 } shown ? shown : picture.GetAttribute("src") ?? "";
            picture.Replace(link);
        }

        foreach (var link in own.QuerySelectorAll("a").Where(link =>
                     link.ParentElement?.Closest("a") is not null || !LeadsSomewhere().IsMatch(link.GetAttribute("href") ?? "")).ToList())
        {
            link.Replace([.. link.ChildNodes]);
        }

        own.QuerySelectorAll("blockquote").ToList().ForEach(quote => quote.SetAttribute("style", QuoteLook));
        own.QuerySelectorAll("table").ToList().ForEach(table => table.SetAttribute("style", TableLook));
        own.QuerySelectorAll("th, td").ToList().ForEach(cell =>
            cell.SetAttribute("style", string.Join("; ", new[] { cell.GetAttribute("style")?.TrimEnd(';'), CellLook }.OfType<string>())));
        return own;
    }
}
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Domain.Contracts;
using Domain.DTOs;
using SmartReader;

namespace Infrastructure.HtmlProcessing;

public record HtmlProcessingResult(
    string? Title,
    string? Content,
    int ContentLength,
    bool Truncated,
    WebPageMetadata? Metadata,
    bool IsPartial,
    string? ErrorMessage)
{
    // How many images the returned body lists, and how many the model would only reach by paging
    // forward. An image it cannot see is one it cannot know to ask for.
    public int ImageCount { get; init; }

    public int ImagesBeyondWindow { get; init; }

    // Where the next window starts, when there is one: the position the cut actually landed on,
    // which the body's length does not reveal — the suffix lengthens it and the back-ups (to a
    // newline, past a partial image entry) shorten it.
    public int? NextOffset { get; init; }
}

public static partial class HtmlProcessor
{
    public static async Task<HtmlProcessingResult> ProcessAsync(BrowseRequest request, string html,
        CancellationToken ct, Uri? pageAddress = null)
    {
        // Parse the string directly. The html came from page.ContentAsync() and is already a
        // correctly-decoded Unicode string; round-tripping it through a byte stream (req.Content)
        // makes AngleSharp re-decode it per the document's <meta charset>, double-encoding accents
        // on pages that declare a legacy charset (e.g. aemet.es / ISO-8859-15).
        var document = new HtmlParser().ParseDocument(html);
        StripNoise(document, pageAddress);

        if (!string.IsNullOrEmpty(request.Selector))
        {
            return ProcessWithSelector(request, document);
        }

        if (request.UseReadability)
        {
            return await ProcessWithReadabilityAsync(request, document.DocumentElement.OuterHtml, document, ct);
        }

        return ProcessFullBody(request, document);
    }

    // What is not the page's text, taken out of the copy being read and never out of the page (the browser
    // goes on acting on that): styles, scripts, frames and drawings, and the address of a picture too small
    // to be listed, which would only lengthen the markdown.
    private static readonly string[] _bloatingImageAttributes =
        ["srcset", "data-src", "data-image", "data-mediabook", "data-path"];

    // On a frame a person can see, written by the browse: what the page calls it and whose it is. Its own
    // document is another read; the text says the frame is there, so its reader knows to look in it.
    public const string FrameMarkAttribute = "data-ziggurat-frame";

    // What follows a visitor around and says nothing of where a link leads.
    private static readonly HashSet<string> _trackingParameters = new(StringComparer.Ordinal)
    {
        "utm_source", "utm_medium", "utm_campaign", "utm_content", "utm_term",
        "ats", "atc", "ata", "ref", "cid", "frm", "noc"
    };

    internal static void StripNoise(IDocument document, Uri? pageAddress = null)
    {
        var relativeTo = RelativeTo(document, pageAddress);
        foreach (var link in document.QuerySelectorAll("a[href]"))
        {
            if (AsRead(link.GetAttribute("href")!, relativeTo, pageAddress) is { } read)
            {
                link.SetAttribute("href", read);
            }
        }

        foreach (var frame in document.QuerySelectorAll($"iframe[{FrameMarkAttribute}]").ToList())
        {
            var note = document.CreateElement("p");
            note.TextContent = $"[frame {frame.GetAttribute(FrameMarkAttribute)}: web_snapshot lists what is in it]";
            frame.Replace(note);
        }

        foreach (var noise in document.QuerySelectorAll("script, style, noscript, iframe, svg").ToList())
        {
            noise.Remove();
        }

        foreach (var img in document.QuerySelectorAll("img"))
        {
            if (!img.HasAttribute(PageImageEntry.RefAttribute))
            {
                img.RemoveAttribute("src");
            }

            foreach (var attribute in _bloatingImageAttributes)
            {
                img.RemoveAttribute(attribute);
            }
        }
    }

    // What the page's relative links are relative to: its own address, unless it names another (<base href>).
    private static Uri? RelativeTo(IDocument document, Uri? pageAddress)
    {
        var named = document.QuerySelector("base[href]")?.GetAttribute("href");
        return named is not null
               && (pageAddress is null ? Uri.TryCreate(named, UriKind.Absolute, out var url) : Uri.TryCreate(pageAddress, named, out url))
               && IsWeb(url)
            ? url
            : pageAddress;
    }

    // A link as the text gives it: without its tracking, from the site's root where it is the site's own, and
    // whole where it is another's. Null for what is not a web address (mailto, javascript) or cannot be told to
    // be one, and for another site's link there is nothing to change in.
    private static string? AsRead(string href, Uri? relativeTo, Uri? pageAddress)
    {
        var isWhole = Uri.TryCreate(href, UriKind.Absolute, out var url) && IsWeb(url);
        if (!isWhole && !(relativeTo is not null && Uri.TryCreate(relativeTo, href, out url) && IsWeb(url)))
        {
            return null;
        }

        var pairs = url!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = pairs.Where(pair => !_trackingParameters.Contains(pair.Split('=')[0])).ToList();
        var ownSite = pageAddress is not null && IsSameSite(url, pageAddress);
        if (!ownSite && isWhole && kept.Count == pairs.Length)
        {
            return null;
        }

        var fromRoot = url.AbsolutePath + (kept.Count > 0 ? "?" + string.Join('&', kept) : "") + url.Fragment;
        return ownSite ? fromRoot : url.GetLeftPart(UriPartial.Authority) + fromRoot;
    }

    private static bool IsWeb(Uri url) => url.Scheme is "http" or "https";

    // Its www and its other scheme are the site's too; another port is another server.
    private static bool IsSameSite(Uri url, Uri page) =>
        (url.Host == page.Host || url.Host == "www." + page.Host)
        && (url.Port == page.Port || (url.IsDefaultPort && page.IsDefaultPort));

    private static HtmlProcessingResult ProcessWithSelector(BrowseRequest request, IDocument document)
    {
        IHtmlCollection<IElement> elements;
        try
        {
            elements = document.QuerySelectorAll(request.Selector!);
        }
        catch (DomException)
        {
            // Written blind, often in another tool's dialect (":has-text"): said, never thrown as the parser's stack.
            return CreatePartialResult(document.Title, ExtractMetadata(document),
                $"'{request.Selector}' is not a CSS selector. Read the page without one, or find the part you want "
                + "with web_snapshot's `find`.");
        }

        if (elements.Length == 0)
        {
            return CreatePartialResult(document.Title, ExtractMetadata(document),
                $"CSS selector '{request.Selector}' did not match any elements");
        }

        var contentParts = elements.Select(e => HtmlConverter.Convert(e, WebFetchOutputFormat.Markdown)).ToList();
        var content = string.Join("\n\n---\n\n", contentParts);

        return CreateSuccessResult(request.MaxLength, request.Offset, document.Title, content,
            ExtractMetadata(document));
    }

    private static HtmlProcessingResult ProcessFullBody(BrowseRequest request, IDocument document)
    {
        var content = HtmlConverter.Convert(document.Body ?? document.DocumentElement, WebFetchOutputFormat.Markdown);

        return CreateSuccessResult(request.MaxLength, request.Offset, document.Title, content,
            ExtractMetadata(document));
    }

    // Readability's fallback. A shop's product page names its content with a main landmark and
    // surrounds it with navigation — ten thousand characters of it on amazon.es, read before the
    // first fact of the product. One outermost landmark holding at least what a trusted extraction
    // holds is the page's own word for its content; several, or a thin one (a hero banner), say
    // nothing, and the body is read whole as before.
    internal static HtmlProcessingResult ProcessMainOrBody(BrowseRequest request, IDocument document)
    {
        var landmarks = document.QuerySelectorAll("main, [role='main']")
            .Where(el => el.ParentElement?.Closest("main, [role='main']") is null)
            .ToList();

        if (landmarks is [var main] && main.TextContent.Trim().Length >= MinTrustedExtractionChars)
        {
            return CreateSuccessResult(request.MaxLength, request.Offset, document.Title,
                HtmlConverter.Convert(main, WebFetchOutputFormat.Markdown), ExtractMetadata(document));
        }

        return ProcessFullBody(request, document);
    }

    private static async Task<HtmlProcessingResult> ProcessWithReadabilityAsync(
        BrowseRequest request, string html, IDocument document, CancellationToken ct)
    {
        var article = await new Reader(request.Url, html).GetArticleAsync(ct);

        if (string.IsNullOrEmpty(article.Content))
        {
            return ProcessMainOrBody(request, document);
        }

        // Readability can also fail by succeeding: on a page whose real content sits in custom
        // elements it scores as non-content, it settles on whatever plain prose is left -- a
        // consent notice, a subscription pitch -- and returns that as the article. Compare what it
        // kept against what the document actually holds, and prefer the body when the two disagree
        // by an order of magnitude.
        if (ReadabilityExtractionLooksTruncated(
                (article.TextContent ?? string.Empty).Length,
                (document.Body?.TextContent ?? string.Empty).Trim().Length))
        {
            return ProcessMainOrBody(request, document);
        }

        var metadata = UpdateMetadataFromArticle(ExtractMetadata(document), article);
        var articleContent = HtmlConverter.Convert(article.Content, WebFetchOutputFormat.Markdown);

        return CreateSuccessResult(request.MaxLength, request.Offset, article.Title, articleContent, metadata);
    }

    // All three bounds are needed to tell a failed extraction from a legitimately thin one.
    // Measured on real captures: reddit yields 625 chars from a 133627-char body (0.47%) and must
    // fall back, while an arstechnica index yields 977 from 59950 (1.63%) and must not. The
    // absolute floor separates those two; the ratio keeps a large-but-minority extraction (bbc at
    // 7.69%) safe; the body floor stops a small page, where a short article is the whole story,
    // from ever being second-guessed.
    private const int MinTrustedExtractionChars = 800;
    private const double MinTrustedExtractionRatio = 0.01;
    private const int MinBodyCharsToDoubt = 10000;

    internal static bool ReadabilityExtractionLooksTruncated(int extractedLength, int bodyLength)
    {
        return extractedLength < MinTrustedExtractionChars
               && bodyLength >= MinBodyCharsToDoubt
               && (double)extractedLength / bodyLength < MinTrustedExtractionRatio;
    }

    private static WebPageMetadata ExtractMetadata(IDocument document)
    {
        string? description = null;
        string? author = null;
        DateOnly? datePublished = null;
        string? siteName = null;

        var metaTags = document.QuerySelectorAll("meta");
        foreach (var meta in metaTags)
        {
            var name = meta.GetAttribute("name")?.ToLowerInvariant();
            var property = meta.GetAttribute("property")?.ToLowerInvariant();
            var content = meta.GetAttribute("content");

            if (string.IsNullOrEmpty(content))
            {
                continue;
            }

            if (name == "description" || property == "og:description")
            {
                description ??= content;
            }
            else if (name == "author")
            {
                author ??= content;
            }
            else if (property == "og:site_name")
            {
                siteName ??= content;
            }
            else if (property == "article:published_time" || name == "date")
            {
                if (DateTime.TryParse(content, out var date))
                {
                    datePublished ??= DateOnly.FromDateTime(date);
                }
            }
        }

        return new WebPageMetadata(description, author, datePublished, siteName);
    }

    private static WebPageMetadata UpdateMetadataFromArticle(WebPageMetadata metadata, Article article)
    {
        return metadata with
        {
            DatePublished = article.PublicationDate.HasValue
                ? DateOnly.FromDateTime(article.PublicationDate.Value)
                : metadata.DatePublished,
            Author = !string.IsNullOrEmpty(article.Author) ? article.Author : metadata.Author,
            SiteName = !string.IsNullOrEmpty(article.SiteName) ? article.SiteName : metadata.SiteName
        };
    }

    private static HtmlProcessingResult CreateSuccessResult(
        int maxLength, int offset, string? title, string content, WebPageMetadata metadata)
    {
        // Stripped before any offset math, so every position — the caller's offset, the total,
        // the next offset — lives in one coordinate space. Stripping the window after slicing
        // made a control-char page report itself truncated with a next offset already read.
        content = ControlCharsRegex().Replace(content, "");

        var totalLength = content.Length;

        if (offset > 0 && offset < content.Length)
        {
            content = content[offset..];
        }
        else if (offset >= content.Length)
        {
            content = "";
        }

        // Counted from the offset on, before truncation slices the tail: "beyond the window"
        // promises that paging forward reaches them, so entries already paged past must not be in
        // the count -- they would send the model forward chasing pictures that are behind it.
        var totalImages = PageImageEntry.Count(content);

        var truncated = content.Length > maxLength;
        var consumed = content.Length;
        if (truncated)
        {
            content = HtmlConverter.Truncate(content, maxLength, out consumed);
        }

        // Counted off the markdown rather than tracked through the walk: the entry shape is the
        // one both this and truncation agree on, so counting what actually reached the model
        // cannot disagree with what it can read.
        var listed = PageImageEntry.Count(content);

        return new HtmlProcessingResult(
            Title: title,
            Content: content,
            ContentLength: totalLength,
            Truncated: truncated,
            Metadata: metadata,
            IsPartial: false,
            ErrorMessage: null
        )
        {
            ImageCount = listed,
            ImagesBeyondWindow = Math.Max(0, totalImages - listed),
            NextOffset = truncated ? offset + consumed : null
        };
    }

    private static HtmlProcessingResult CreatePartialResult(
        string? title, WebPageMetadata metadata, string errorMessage)
    {
        return new HtmlProcessingResult(
            Title: title,
            Content: errorMessage,
            ContentLength: 0,
            Truncated: false,
            Metadata: metadata,
            IsPartial: true,
            ErrorMessage: errorMessage
        );
    }

    // Matches control chars U+0000-U+001F except \t (0x09), \n (0x0A), \r (0x0D)
    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F]")]
    private static partial Regex ControlCharsRegex();
}
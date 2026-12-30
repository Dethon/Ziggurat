using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Domain.Contracts;
using Domain.Tools.FileSystem;

namespace Infrastructure.HtmlProcessing;

// A page with a script or a picture of somewhere else would be drawn broken, in a frame that runs neither: it
// goes to the person as the file it is, and the model learns what to leave out. A miss here costs a blank
// spot in a drawing, no more, since the frame is what keeps a page in.
public sealed partial class VisualReader : IVisualReader
{
    // A page is parsed here and laid out on a phone; past this it is an export, not a picture of something.
    public const int MaxBytes = 5 * 1024 * 1024;

    private const int MostNamed = 3;
    private const int LongestNamed = 80;

    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly HtmlParser _parser = new();

    public VisualReading Read(ReadOnlyMemory<byte> page)
    {
        if (page.Length > MaxBytes)
        {
            return new VisualReading.AFile($"it is over {MaxBytes / (1024 * 1024)} MB");
        }

        string html;
        try
        {
            // A byte-order mark would be a letter in the middle of the kept page, and a letter begins its body.
            html = _utf8.GetString(page.Span).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return new VisualReading.AFile("it is not UTF-8 text");
        }

        using var document = _parser.ParseDocument(html);
        var lacking = Lacking(document).ToList();
        return lacking.Count > 0
            ? new VisualReading.AFile(string.Join("; ", lacking))
            : new VisualReading.Drawn(_utf8.GetBytes(Start + html));
    }

    // Ahead of the page as it was written, doctype and all: a parser takes the first doctype and folds a later
    // <html> and <head> into the ones it is in, so nothing of the page has to be found and cut open.
    private const string Start = $"<!doctype html><meta charset=\"utf-8\"><style>{VisualStylesheet.Css}</style>";

    private static IEnumerable<string> Lacking(IDocument document)
    {
        if (document.QuerySelector("script") is not null)
        {
            yield return "it has a script";
        }

        var handlers = document.All
            .SelectMany(e => e.Attributes)
            .Select(a => a.Name)
            .Where(name => name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (handlers.Count > 0)
        {
            yield return $"it has script in attributes ({Named(handlers)})";
        }

        var frames = document.QuerySelectorAll("iframe, frame, object, embed").Select(e => e.LocalName).ToList();
        if (frames.Count > 0)
        {
            yield return $"it embeds another page ({Named(frames)})";
        }

        var outside = document.All.SelectMany(Loads).Where(IsOutside).ToList();
        if (outside.Count > 0)
        {
            yield return $"it loads what is not inside it ({Named(outside)})";
        }
    }

    // The addresses an element is drawn from. A link leads somewhere and draws nothing, an SVG one included.
    private static IEnumerable<string> Loads(IElement element)
    {
        string?[] addresses = element switch
        {
            { LocalName: "link" } when element.GetAttribute("rel")?.Contains("stylesheet", StringComparison.OrdinalIgnoreCase) == true =>
                [element.GetAttribute("href")],
            { LocalName: "img" or "source" or "video" or "audio" or "track" or "input" } =>
                [element.GetAttribute("src"), element.GetAttribute("poster")],
            { NamespaceUri: "http://www.w3.org/2000/svg", LocalName: not "a" } =>
                [element.GetAttribute("href"), element.GetAttribute("xlink:href")],
            _ => []
        };
        var css = element.LocalName == "style" ? element.TextContent : element.GetAttribute("style");
        return
        [
            .. addresses.OfType<string>(),
            .. Candidate.Matches(element.GetAttribute("srcset") ?? "").Select(m => m.Groups["address"].Value),
            .. Imported.Matches(css ?? "").Concat(Url.Matches(css ?? "")).Select(m => m.Groups["address"].Value)
        ];
    }

    private static bool IsOutside(string address) =>
        address.Trim() is { Length: > 0 } written
        && written[0] != '#'
        && !written.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    private static string Named(IEnumerable<string> names)
    {
        var distinct = names.Distinct(StringComparer.Ordinal).ToList();
        var named = string.Join(", ", distinct.Take(MostNamed).Select(n => n.Length <= LongestNamed ? n : n[..LongestNamed] + "…"));
        return distinct.Count <= MostNamed ? named : $"{named} and {distinct.Count - MostNamed} more";
    }

    // No two runs of spaces side by side: each would try every share of a long one, and the page is not trusted.
    [GeneratedRegex("""(?:^\s*|,\s+)(?<address>\S+)""")]
    private static partial Regex Candidate { get; }

    [GeneratedRegex("""@import\s+["'](?<address>[^"']*)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex Imported { get; }

    [GeneratedRegex("""url\(\s*(?:"(?<address>[^"]*)"|'(?<address>[^']*)'|(?<address>[^"')\s]*))""", RegexOptions.IgnoreCase)]
    private static partial Regex Url { get; }
}
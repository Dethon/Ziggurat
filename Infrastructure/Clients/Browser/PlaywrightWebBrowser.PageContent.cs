using Domain.Contracts;
using Infrastructure.HtmlProcessing;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What a browse reads beside the text: images measured and stamped, noise stripped, JSON-LD.
public partial class PlaywrightWebBrowser
{
    private static async Task<int> StripDomNoiseAsync(IPage page, int startImageNumber)
    {
        try
        {
            return await page.EvaluateAsync<int>($$"""
                (startNumber) => {
                    const MIN_IMAGE_SIDE = {{PageImageEntry.MinRenderedSide}};
                    // Measured before anything below removes a node: with <style> gone, a CSS-sized image
                    // measures at its intrinsic size (zero before its bytes arrive) and filters out as
                    // furniture. Every box is read before any attribute is written: a write between reads
                    // forces a reflow per image.
                    const images = Array.from(document.querySelectorAll('img'));
                    const boxes = images.map(img => {
                        const rect = img.getBoundingClientRect();
                        return {
                            w: Math.round(rect.width || img.naturalWidth || 0),
                            h: Math.round(rect.height || img.naturalHeight || 0)
                        };
                    });

                    // Survivors only, in document order, so the ref an entry writes is the one this page
                    // answers to; counted here, not in the extractor, as the fetch resolves against this DOM.
                    let stampedCount = 0;

                    images.forEach((img, i) => {
                        const { w, h } = boxes[i];
                        const survives = w >= MIN_IMAGE_SIDE && h >= MIN_IMAGE_SIDE;

                        if (survives) {
                            stampedCount++;
                            img.setAttribute('data-img-w', String(w));
                            img.setAttribute('data-img-h', String(h));
                            img.setAttribute('data-img-ref', 'i-' + (startNumber + stampedCount - 1));
                        } else {
                            img.removeAttribute('data-img-ref');
                        }

                        // A survivor keeps its src for the fetch to resolve its ref against; the rest only
                        // bloat the markdown.
                        if (!survives) {
                            img.removeAttribute('src');
                        }

                        img.removeAttribute('srcset');
                        img.removeAttribute('data-src');
                        img.removeAttribute('data-image');
                        img.removeAttribute('data-mediabook');
                        img.removeAttribute('data-path');
                    });

                    document.querySelectorAll('script, style, noscript').forEach(el => el.remove());
                    document.querySelectorAll('iframe').forEach(el => el.remove());
                    document.querySelectorAll('svg').forEach(el => el.remove());

                    // The document a browse read, and at which address: a later window reads this
                    // document only while it still holds the mark there (ReadNextWindowAsync).
                    document.documentElement.setAttribute('{{ReadMark}}', location.href);

                    const currentHost = location.hostname;
                    document.querySelectorAll('a[href]').forEach(a => {
                        try {
                            const url = new URL(a.href);
                            ['utm_source','utm_medium','utm_campaign','utm_content','utm_term',
                             'ats','atc','ata','ref','cid','frm','noc'].forEach(p => url.searchParams.delete(p));
                            if (url.hostname === currentHost || url.hostname === 'www.' + currentHost) {
                                a.setAttribute('href', url.pathname + url.search + url.hash);
                            } else {
                                a.setAttribute('href', url.toString());
                            }
                        } catch { /* skip malformed URLs */ }
                    });

                    return stampedCount;
                }
            """, startImageNumber);
        }
        catch
        {
            // Best-effort: the content can still be processed without it.
            return 0;
        }
    }

    internal static IReadOnlyList<StructuredData> ExtractStructuredData(string html)
    {
        var matches = System.Text.RegularExpressions.Regex.Matches(html,
            @"<script[^>]*type=[""']application/ld\+json[""'][^>]*>(.*?)</script>",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return matches
            .SelectMany(match =>
            {
                try
                {
                    var json = match.Groups[1].Value.Trim();
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("@graph", out var graph) &&
                        graph.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        // ToList() inside the try: lazily, a per-item throw would escape this catch and fail
                        // the whole browse.
                        return graph.EnumerateArray()
                            .Select(item => new StructuredData(ReadType(item), item.GetRawText()))
                            .ToList()
                            .AsEnumerable();
                    }

                    return new[] { new StructuredData(ReadType(root), json) }.AsEnumerable();
                }
                catch
                {
                    return Enumerable.Empty<StructuredData>();
                }
            })
            .ToList();
    }

    // "@type" may be a string or an array of strings; product pages ship both.
    private static string ReadType(System.Text.Json.JsonElement element)
    {
        if (!element.TryGetProperty("@type", out var type))
        {
            return "Unknown";
        }

        return type.ValueKind switch
        {
            System.Text.Json.JsonValueKind.String => type.GetString() ?? "Unknown",
            System.Text.Json.JsonValueKind.Array => type.EnumerateArray()
                .Where(t => t.ValueKind == System.Text.Json.JsonValueKind.String)
                .Select(t => t.GetString())
                .FirstOrDefault(t => !string.IsNullOrEmpty(t)) ?? "Unknown",
            _ => "Unknown"
        };
    }
}
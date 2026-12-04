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
                    // Measure every image as the reader would have seen it, then keep the address
                    // only for the ones big enough to be about something. Markup width/height is
                    // never consulted: it lies as often as it is absent, and a stylesheet-sized
                    // image carries neither. One pass over the whole page, so measuring an
                    // image-heavy page costs no round trip per image.
                    //
                    // This runs before anything below removes a node, and must stay there: with
                    // <style> stripped first, a stylesheet-sized image measures at its intrinsic
                    // size -- zero for one whose bytes have not arrived -- and every CSS-sized
                    // content image on the page filters out as furniture.
                    //
                    // getBoundingClientRect is read for every image before any attribute is
                    // written, because writing into the DOM between reads forces a reflow per
                    // image -- the difference between one layout pass and hundreds.
                    const images = Array.from(document.querySelectorAll('img'));
                    const boxes = images.map(img => {
                        const rect = img.getBoundingClientRect();
                        return {
                            w: Math.round(rect.width || img.naturalWidth || 0),
                            h: Math.round(rect.height || img.naturalHeight || 0)
                        };
                    });

                    // Numbered over survivors only, in document order, so the ref the entry writes
                    // is the ref this page answers to. The counter lives here rather than in the
                    // extractor because the fetch resolves against this DOM, not against the text.
                    // It starts where the session left off, so a number stamped here was never
                    // stamped by an earlier page or pass.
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

                        // The address is stripped for everything that did not survive, as before:
                        // long CDN URLs bloat the markdown and buy nothing. A survivor keeps its
                        // src so the fetch can resolve the ref against it.
                        if (!survives) {
                            img.removeAttribute('src');
                        }

                        img.removeAttribute('srcset');
                        img.removeAttribute('data-src');
                        img.removeAttribute('data-image');
                        img.removeAttribute('data-mediabook');
                        img.removeAttribute('data-path');
                    });

                    // Remove script/style/noscript — they contribute nothing to text content
                    document.querySelectorAll('script, style, noscript').forEach(el => el.remove());

                    // Remove iframes (ads, trackers) — they contribute no text content
                    document.querySelectorAll('iframe').forEach(el => el.remove());

                    // Remove SVGs — icons/graphics that bloat HTML without adding text value
                    document.querySelectorAll('svg').forEach(el => el.remove());

                    // The document a browse read, and at which address: a later window reads this
                    // document only while it still holds the mark there (ReadNextWindowAsync).
                    document.documentElement.setAttribute('{{ReadMark}}', location.href);

                    // Compact link hrefs: strip tracking params and shorten same-site URLs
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
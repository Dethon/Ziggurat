using Domain.Contracts;
using Infrastructure.HtmlProcessing;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What a browse reads beside the text: images measured and stamped, the document marked as read, JSON-LD.
public partial class PlaywrightWebBrowser
{
    // Writes on the live page only what a later call finds it by: each listed picture's ref and size, and the
    // mark of the document read. What makes clean markdown (no styles, scripts, frames or drawings, no address
    // on a picture too small to list) is taken out of the parsed copy (HtmlProcessor.StripNoise): taken out of
    // the page itself, every snapshot, action and screenshot after a browse ran on a page with its inline
    // styles, its icons and its embedded widgets gone.
    private static async Task<int> MarkForReadingAsync(IPage page, int startImageNumber)
    {
        try
        {
            return await page.EvaluateAsync<int>($$"""
                (startNumber) => {
                    const MIN_IMAGE_SIDE = {{PageImageEntry.MinRenderedSide}};
                    // Every box is read before any attribute is written: a write between reads forces a
                    // reflow per image.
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
                    });

                    // A frame a person can see is named for the text (HtmlProcessor.StripNoise): what the page
                    // calls it, and the site whose document it shows.
                    document.querySelectorAll('iframe').forEach(frame => {
                        const box = frame.getBoundingClientRect();
                        const style = getComputedStyle(frame);
                        const shown = box.width >= 100 && box.height >= 50
                            && style.visibility !== 'hidden' && style.display !== 'none';
                        if (!shown) {
                            frame.removeAttribute('{{HtmlProcessor.FrameMarkAttribute}}');
                            return;
                        }
                        const name = (frame.getAttribute('title') || frame.getAttribute('aria-label')
                            || frame.getAttribute('name') || '').trim().substring(0, 80);
                        let host = '';
                        try { host = new URL(frame.src, location.href).hostname; } catch { /* srcdoc, or no address */ }
                        frame.setAttribute('{{HtmlProcessor.FrameMarkAttribute}}',
                            [name && '"' + name + '"', host && 'from ' + host].filter(Boolean).join(' ') || 'unnamed');
                    });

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
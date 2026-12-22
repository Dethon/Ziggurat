using System.Text.Json;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What a site puts in front of a page to tell people from programs, told apart by what gets past it: one the
// browser's own script clears is waited out, one a person has to answer is theirs, and one that turned the
// browser away is not asked again. A wall is told by its vendor's own marks, never by words an article about
// one would use, and only on a page that says little else.
internal static class BotWalls
{
    // How long a check that clears itself is given: they take a few seconds, or never pass.
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(500);

    // More text than this and the page is a page, whatever it embeds.
    private const int WallTextLength = 1500;

    // Of the document alone: the page's own globals are not asked for, which a bot check could see.
    private const string ProbeScript =
        """
        () => {
            const marks = ['#cf-error-details', '#challenge-form', '#challenge-running', '#challenge-stage',
                '#cf-challenge-running', '#px-captcha', '#px-captcha-wrapper', '#sec-if-cpt-container', '#sec-cpt-if',
                'awswaf-captcha', '#captcha-container', '#challenge-container', '.g-recaptcha', '.h-captcha', '.cf-turnstile'];
            const shown = el => { const r = el.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
            const found = marks.map(mark => [mark, document.querySelector(mark)]).filter(([, el]) => el);
            const text = (document.body?.innerText || '').trim();
            return {
                url: location.href,
                text: text.substring(0, 1500),
                length: text.length,
                status: performance.getEntriesByType('navigation')[0]?.responseStatus || 0,
                marks: found.map(([mark]) => mark),
                shown: found.filter(([, el]) => shown(el)).map(([mark]) => mark),
                sources: [...document.querySelectorAll('script[src], iframe[src]')].map(el => el.src),
                cloudflare: [...document.scripts].some(s => !s.src && s.textContent.includes('_cf_chl_opt'))
            };
        }
        """;

    internal sealed record Probe(
        string Url, string Text, int Length, int Status, IReadOnlyList<string> Marks, IReadOnlyList<string> Shown,
        IReadOnlyList<string> Sources, bool Cloudflare)
    {
        public bool Has(params string[] marks) => Marks.Any(marks.Contains);

        public bool Shows(params string[] marks) => Shown.Any(marks.Contains);

        public bool Says(params string[] words) =>
            words.Any(said => Text.Contains(said, StringComparison.OrdinalIgnoreCase));

        public string? Loads(string part) =>
            Sources.FirstOrDefault(source => source.Contains(part, StringComparison.OrdinalIgnoreCase));
    }

    internal static BotWall? Classify(Probe page)
    {
        // Laid over a page as often as in its place.
        if (page.Shows("#px-captcha", "#px-captcha-wrapper"))
        {
            return new BotWall("HUMAN", BotWallKind.Person);
        }

        if (page.Length >= WallTextLength)
        {
            return null;
        }

        return OfCloudflare(page) ?? OfDataDome(page) ?? OfAkamai(page) ?? OfOthers(page);
    }

    private static BotWall? OfCloudflare(Probe page)
    {
        if (page.Has("#cf-error-details") && page.Status is 403 or 429
            || page.Says("you have been blocked") && page.Says("cloudflare"))
        {
            return new BotWall("Cloudflare", BotWallKind.Refused);
        }

        return page.Cloudflare
               || page.Has("#challenge-form", "#challenge-running", "#challenge-stage", "#cf-challenge-running")
            ? new BotWall("Cloudflare", BotWallKind.Clearing)
            : null;
    }

    private static BotWall? OfDataDome(Probe page) => page.Loads("captcha-delivery.com") switch
    {
        null => null,

        // Its own word for a visitor it will not let answer the captcha.
        { } source when source.Contains("t=bv", StringComparison.Ordinal) => new BotWall("DataDome", BotWallKind.Refused),
        { } source when source.Contains("/interstitial/", StringComparison.Ordinal)
                        || source.EndsWith("/i.js", StringComparison.Ordinal) => new BotWall("DataDome", BotWallKind.Clearing),
        _ => new BotWall("DataDome", BotWallKind.Person)
    };

    private static BotWall? OfAkamai(Probe page) =>
        page.Has("#sec-if-cpt-container", "#sec-cpt-if") ? new BotWall("Akamai", BotWallKind.Clearing)
        : page.Status == 403 && page.Says("Access Denied") && page.Says("Reference #", "errors.edgesuite.net")
            ? new BotWall("Akamai", BotWallKind.Refused)
            : null;

    private static BotWall? OfOthers(Probe page)
    {
        if (page.Loads("_Incapsula_Resource") is not null && page.Says("Incapsula incident") || page.Says("Incapsula incident ID"))
        {
            return new BotWall("Imperva", BotWallKind.Person);
        }

        if (page.Loads("awswaf.com") is not null)
        {
            return page.Has("awswaf-captcha", "#captcha-container") ? new BotWall("AWS WAF", BotWallKind.Person)
                : page.Has("#challenge-container") ? new BotWall("AWS WAF", BotWallKind.Clearing)
                : null;
        }

        if (Uri.TryCreate(page.Url, UriKind.Absolute, out var at)
            && at.AbsolutePath.StartsWith("/sorry/", StringComparison.Ordinal)
            && at.Host.Contains("google.", StringComparison.OrdinalIgnoreCase))
        {
            return new BotWall("Google", BotWallKind.Person);
        }

        // A captcha on a form is the form's. On a refusal that says little else, it is the page.
        return page.Status is 403 or 429 or 503 && page.Has(".g-recaptcha", ".h-captcha", ".cf-turnstile")
            ? new BotWall("a captcha", BotWallKind.Person)
            : null;
    }

    // The wall the page stands behind once whatever clears itself had its time, or null; Cleared where one did
    // and the document read before is gone. One still standing when its time is up wants a person after all.
    public static async Task<(BotWall? Wall, bool Cleared)> SettleAsync(
        IPage page, TimeSpan patience, TimeProvider time, CancellationToken ct)
    {
        var began = time.GetTimestamp();
        BotWall? clearing = null;
        while (true)
        {
            var (read, wall) = await ReadAsync(page);
            if (read && wall is not { Kind: BotWallKind.Clearing })
            {
                return (wall, Cleared: clearing is not null && wall is null);
            }

            clearing = wall ?? clearing;
            if (time.GetElapsedTime(began) >= patience)
            {
                return (clearing is null ? null : clearing with { Kind = BotWallKind.Person }, false);
            }

            await Task.Delay(_pollInterval, time, ct);
        }
    }

    // Read is false for a page between two documents, which is a check being passed.
    private static async Task<(bool Read, BotWall? Wall)> ReadAsync(IPage page)
    {
        try
        {
            var probe = await page.EvaluateAsync<JsonElement>(ProbeScript);
            return (true, probe.ValueKind == JsonValueKind.Object
                          && probe.Deserialize<Probe>(JsonSerializerOptions.Web) is { } found
                ? Classify(found)
                : null);
        }
        catch (PlaywrightException ex) when (!BrowserSessionManager.IsConnectionClosed(ex))
        {
            return (false, null);
        }
    }
}
using System.Text.Json;
using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.Tools.Web;

namespace Infrastructure.Clients.Browser;

// What stands in a page's place, as it is told, and what a browse gets past it with where something does
// (WallPass): the address its captcha is answered at, or the one button it is.
internal sealed record StandingWall(BotWall Told, string? CaptchaUrl = null, string? Button = null);

// What a site puts in front of a page to tell people from programs, told apart by what gets past it: one the
// browser's own script clears is waited out, one that is a lone button is pressed by whoever may ask for the page
// again, one a person has to answer is theirs, and one that turned the browser away is not asked again. A wall is
// told by its vendor's own marks, never by words an article about one would use, and only on a page that says
// little else.
internal static partial class BotWalls
{
    // How long a check that clears itself is given: they take a few seconds, or never pass.
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(500);

    // More text than this and the page is a page, whatever it embeds.
    private const int WallTextLength = 1500;

    // A storefront's lone button is its gate only on a page that says no more than the gate does, and only where it
    // asks for something: one that summed up an order says what is in it, and one that places it posts.
    private const int GateTextLength = 500;

    private const string AmazonsForm = "/errors/validateCaptcha";

    // Of the document alone: the page's own globals are not asked for, which a bot check could see.
    private const string ProbeScript =
        """
        () => {
            const marks = ['#cf-error-details', '#challenge-form', '#challenge-running', '#challenge-stage',
                '#cf-challenge-running', '#px-captcha', '#px-captcha-wrapper', '#sec-if-cpt-container', '#sec-cpt-if',
                'awswaf-captcha', '#captcha-container', '#challenge-container', '.g-recaptcha', '.h-captcha', '.cf-turnstile'];
            const shown = el => { const r = el.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
            const found = marks.map(mark => [mark, document.querySelector(mark)]).filter(([, el]) => el);
            const button = "button, input[type='submit']";
            const field = "input:not([type='hidden']):not([type='submit']), textarea, select, img[src*='/captcha/']";
            const text = (document.body?.innerText || '').trim();
            return {
                url: location.href,
                text: text.substring(0, 1500),
                length: text.length,
                status: performance.getEntriesByType('navigation')[0]?.responseStatus || 0,
                marks: found.map(([mark]) => mark),
                shown: found.filter(([, el]) => shown(el)).map(([mark]) => mark),
                sources: [...document.querySelectorAll('script[src], iframe[src]')].map(el => el.src),
                cloudflare: [...document.scripts].some(s => !s.src && s.textContent.includes('_cf_chl_opt')),
                forms: [...document.querySelectorAll('form')].map(form => ({
                    action: form.getAttribute('action') || '',
                    onlyAButton: !!form.querySelector(button) && !form.querySelector(field),
                    posts: (form.getAttribute('method') || '').toLowerCase() === 'post'
                }))
            };
        }
        """;

    internal sealed record Probe(
        string Url, string Text, int Length, int Status, IReadOnlyList<string> Marks, IReadOnlyList<string> Shown,
        IReadOnlyList<string> Sources, bool Cloudflare, IReadOnlyList<Form> Forms)
    {
        public bool Has(params string[] marks) => Marks.Any(marks.Contains);

        public bool Shows(params string[] marks) => Shown.Any(marks.Contains);

        public bool Says(params string[] words) =>
            words.Any(said => Text.Contains(said, StringComparison.OrdinalIgnoreCase));

        public IReadOnlyList<string> From(string part) =>
            [.. Sources.Where(source => source.Contains(part, StringComparison.OrdinalIgnoreCase))];

        public bool Loads(string part) => From(part).Count > 0;
    }

    // OnlyAButton: nothing in it to type, choose or read off a picture.
    internal sealed record Form(string Action, bool OnlyAButton, bool Posts = false);

    internal static StandingWall? Classify(Probe page)
    {
        // Laid over a page as often as in its place.
        if (page.Shows("#px-captcha", "#px-captcha-wrapper"))
        {
            return Told("HUMAN", BotWallKind.Person);
        }

        if (page.Length >= WallTextLength)
        {
            return null;
        }

        return OfCloudflare(page) ?? OfDataDome(page) ?? OfAkamai(page) ?? OfAmazon(page) ?? OfOthers(page);
    }

    private static StandingWall Told(string vendor, BotWallKind kind) => new(new BotWall(vendor, kind));

    private static StandingWall? OfCloudflare(Probe page)
    {
        if (page.Has("#cf-error-details") && page.Status is 403 or 429
            || page.Says("you have been blocked") && page.Says("cloudflare"))
        {
            return Told("Cloudflare", BotWallKind.Refused);
        }

        return page.Cloudflare
               || page.Has("#challenge-form", "#challenge-running", "#challenge-stage", "#cf-challenge-running")
            ? Told("Cloudflare", BotWallKind.Clearing)
            : null;
    }

    // Its script comes first and puts what it wants in a frame of its own a moment later: a captcha, a check that
    // clears itself, or a ban, which is the captcha's address with its word for a visitor it will not let answer.
    // Until the frame is there nobody can say which. The tag every page of a guarded site carries comes from
    // elsewhere (js.datadome.co) and is no wall.
    private static StandingWall? OfDataDome(Probe page)
    {
        var sources = page.From("captcha-delivery.com");
        return sources.Count == 0 ? null
            : sources.Any(source => DataDomesBan().IsMatch(source)) ? Told("DataDome", BotWallKind.Refused)
            : sources.FirstOrDefault(source => source.Contains("/captcha/", StringComparison.Ordinal)) is { } captcha
                ? Told("DataDome", BotWallKind.Person) with { CaptchaUrl = captcha }
                : Told("DataDome", BotWallKind.Clearing);
    }

    [GeneratedRegex("[?&]t=bv(&|$)")]
    private static partial Regex DataDomesBan();

    private static StandingWall? OfAkamai(Probe page) =>
        page.Has("#sec-if-cpt-container", "#sec-cpt-if") ? Told("Akamai", BotWallKind.Clearing)
        : page.Status == 403 && page.Says("Access Denied") && page.Says("Reference #", "errors.edgesuite.net")
            ? Told("Akamai", BotWallKind.Refused)
            : null;

    // A heading and one form whose only control is a button, or a picture of characters to type. No other form is
    // ever taken for it: a lone button elsewhere subscribes, or buys.
    private static StandingWall? OfAmazon(Probe page)
    {
        if (page.Forms.Where(form => form.Action.Contains(AmazonsForm, StringComparison.Ordinal)).ToList() is { Count: > 0 } gates)
        {
            return gates is [{ OnlyAButton: true }]
                ? Told("Amazon", BotWallKind.Button) with { Button = $"form[action*='{AmazonsForm}']" }
                : Told("Amazon", BotWallKind.Person);
        }

        return page.Forms is [{ OnlyAButton: true, Posts: false }] && page.Length < GateTextLength && IsAmazons(page.Url)
            ? Told("Amazon", BotWallKind.Button) with { Button = "form" }
            : null;
    }

    private static bool IsAmazons(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var at)
        && RegistrableDomain.Of(at.Host).StartsWith("amazon.", StringComparison.OrdinalIgnoreCase);

    private static StandingWall? OfOthers(Probe page)
    {
        if (page.Loads("_Incapsula_Resource") && page.Says("Incapsula incident") || page.Says("Incapsula incident ID"))
        {
            return Told("Imperva", BotWallKind.Person);
        }

        if (page.Loads("awswaf.com"))
        {
            return page.Has("awswaf-captcha", "#captcha-container") ? Told("AWS WAF", BotWallKind.Person)
                : page.Has("#challenge-container") ? Told("AWS WAF", BotWallKind.Clearing)
                : null;
        }

        if (Uri.TryCreate(page.Url, UriKind.Absolute, out var at)
            && at.AbsolutePath.StartsWith("/sorry/", StringComparison.Ordinal)
            && at.Host.Contains("google.", StringComparison.OrdinalIgnoreCase))
        {
            return Told("Google", BotWallKind.Person);
        }

        // A captcha on a form is the form's. On a refusal that says little else, it is the page.
        return page.Status is 403 or 429 or 503 && page.Has(".g-recaptcha", ".h-captcha", ".cf-turnstile")
            ? Told("a captcha", BotWallKind.Person)
            : null;
    }

    // The wall the page stands behind once whatever clears itself had its time, or null; Cleared where one did
    // and the document read before is gone. One still standing when its time is up wants a person after all.
    public static async Task<(StandingWall? Wall, bool Cleared)> SettleAsync(
        BoundedPage page, TimeSpan patience, CancellationToken ct)
    {
        var began = page.Time.GetTimestamp();
        StandingWall? clearing = null;
        while (true)
        {
            var (read, wall) = await ReadAsync(page).IfBetweenDocumentsAsync((false, null));
            if (read && wall is not { Told.Kind: BotWallKind.Clearing })
            {
                return (wall, Cleared: clearing is not null && wall is null);
            }

            clearing = wall ?? clearing;
            if (page.Time.GetElapsedTime(began) >= patience)
            {
                return (clearing is null ? null : Told(clearing.Told.Vendor, BotWallKind.Person), false);
            }

            await Task.Delay(_pollInterval, page.Time, ct);
        }
    }

    // Read is false for a page between two documents, which is a check being passed.
    private static async Task<(bool Read, StandingWall? Wall)> ReadAsync(BoundedPage page)
    {
        var probe = await page.EvaluateAsync<JsonElement>(ProbeScript);
        return (true, probe.ValueKind == JsonValueKind.Object
                      && probe.Deserialize<Probe>(JsonSerializerOptions.Web) is { } found
            ? Classify(found)
            : null);
    }
}
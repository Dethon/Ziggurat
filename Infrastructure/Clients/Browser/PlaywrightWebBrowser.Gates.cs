using System.Text.RegularExpressions;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What stands where the page should be: a DataDome captcha, solved when a solver is configured, and Amazon's
// click-through gate, pressed.
public partial class PlaywrightWebBrowser
{
    // Anchored on a boundary: a bare "dd.js" matched hashed bundles ending in "dd" and flagged all of github.com.
    private static readonly Regex _dataDomeLoaderPattern =
        new("""[/"'=]dd\.js\b""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static bool ContainsCaptcha(string html)
    {
        return html.Contains("captcha-delivery.com", StringComparison.OrdinalIgnoreCase) ||
               html.Contains("datadome", StringComparison.OrdinalIgnoreCase) ||
               _dataDomeLoaderPattern.IsMatch(html);
    }

    // Amazon's gate: one form whose only control is a button, at /errors/validateCaptcha or, on an Amazon
    // storefront, by that shape alone. A picture captcha is the person's to read; no other form is ever pressed.
    private const string ValidateCaptchaForm = "form[action*='/errors/validateCaptcha']";

    internal static string? ClickThroughGateForm(string html, string url)
    {
        var onAmazon = Uri.TryCreate(url, UriKind.Absolute, out var uri)
                       && Domain.Tools.Web.RegistrableDomain.Of(uri.Host).StartsWith("amazon.", StringComparison.OrdinalIgnoreCase);
        if (!onAmazon && !html.Contains("/errors/validateCaptcha", StringComparison.Ordinal))
        {
            return null;
        }

        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
        if (document.QuerySelector("img[src*='/captcha/']") is not null)
        {
            return null;
        }

        static bool onlyAButton(AngleSharp.Dom.IElement form) =>
            form.QuerySelector("button, input[type='submit']") is not null
            && form.QuerySelector("input:not([type='hidden']):not([type='submit']), textarea, select") is null;

        return document.QuerySelectorAll(ValidateCaptchaForm) is [var known] && onlyAButton(known) ? ValidateCaptchaForm
            : onAmazon && document.QuerySelectorAll("form") is [var only] && onlyAButton(only) ? "form"
            : null;
    }

    // False when the press or its navigation fails: the browse then reads the gate as it stands.
    private async Task<bool> PassClickThroughGateAsync(BoundedPage page, string form)
    {
        var before = page.Url;
        try
        {
            // Listening before the press: a wait begun after it races the navigation.
            var navigated = page.Playwright.WaitForURLAsync(url => url != before,
                new() { Timeout = _navigationTimeoutMs, WaitUntil = WaitUntilState.Commit });
            _ = navigated.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);

            await page.Main.Locator($"{form} button, {form} input[type='submit']")
                .First.ClickAsync();
            await navigated;
            return true;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return false;
        }
    }

    private async Task<(bool Solved, string? Message)> TrySolveCaptchaAsync(
        BoundedPage page,
        string websiteUrl,
        string html,
        CancellationToken ct)
    {
        if (captchaSolver == null)
        {
            return (false, "CAPTCHA detected but no solver configured");
        }

        var captchaUrl = ExtractCaptchaUrl(html);
        if (string.IsNullOrEmpty(captchaUrl))
        {
            return (false, "CAPTCHA detected but could not extract CAPTCHA URL");
        }

        // Camoufox generates its own user agent.
        var userAgent = await page.EvaluateAsync<string>("navigator.userAgent");

        var request = new DataDomeCaptchaRequest(
            WebsiteUrl: websiteUrl,
            CaptchaUrl: captchaUrl,
            UserAgent: userAgent
        );

        var solution = await captchaSolver.SolveDataDomeAsync(request, ct);

        if (!solution.Success || string.IsNullOrEmpty(solution.Cookie))
        {
            return (false, solution.ErrorMessage ?? "CAPTCHA solving failed");
        }

        await SetDataDomeCookieAsync(page.Playwright.Context, websiteUrl, solution.Cookie);
        return (true, "CAPTCHA solved successfully");
    }

    private static string? ExtractCaptchaUrl(string html)
    {
        var patterns = new[]
        {
            "src=\"(https://geo\\.captcha-delivery\\.com/[^\"]+)\"",
            @"src='(https://geo\.captcha-delivery\.com/[^']+)'",
            "(https://geo\\.captcha-delivery\\.com/captcha/[^\\s\"'<>]+)"
        };

        return patterns
            .Select(pattern => Regex.Match(html, pattern))
            .Where(match => match is { Success: true, Groups.Count: > 1 })
            .Select(match => match.Groups[1].Value)
            .FirstOrDefault();
    }

    // Into the solving page's own context: a cookie solved for a person's tab is that person's alone.
    private static async Task SetDataDomeCookieAsync(IBrowserContext context, string websiteUrl, string cookieValue)
    {
        var uri = new Uri(websiteUrl);

        var cookieParts = cookieValue.Split('=', 2);
        var cookieName = cookieParts.Length > 0 ? cookieParts[0] : "datadome";
        var cookieVal = cookieParts.Length > 1 ? cookieParts[1] : cookieValue;

        await context.AddCookiesAsync(
        [
            new Cookie
            {
                Name = cookieName,
                Value = cookieVal,
                Domain = uri.Host,
                Path = "/",
                Secure = uri.Scheme == "https",
                HttpOnly = true
            }
        ]);
    }
}
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What a browse may still ask for its page again over, each a bounded number of times: a page that sent itself onto
// an error, a button in its place, a captcha solved. Null where the page is not to be asked for again at all: one an
// action led to can be a posted form's answer, which a second load posts again.
internal sealed record AsksLeft(bool AfterAnError = true, bool AfterAButton = true, int AfterACaptcha = 2);

// Getting past a wall with nobody asked (BotWalls tells which one stands). Only for a page that is asked for again
// afterwards: neither leaves the browser on the page it wanted.
internal sealed class WallPass(ICaptchaSolver? solver, float navigationTimeoutMs)
{
    // Next is what is left to ask with once the wall is passed, null where nothing passed it. Reload: the page behind
    // is at the wall's own address. Why: what a solver that was asked said instead.
    public async Task<(AsksLeft? Next, bool Reload, string? Why)> TryAsync(
        BoundedPage page, StandingWall wall, AsksLeft left, CancellationToken ct) => wall switch
        {
            { Button: { } form } when left.AfterAButton && await PressAsync(page, form, ct) =>
                (left with { AfterAButton = false }, false, null),
            { CaptchaUrl: { } captcha } when left.AfterACaptcha > 0 && solver is not null =>
                await SolveAsync(page, captcha, ct) is { } why
                    ? (null, false, why)
                    : (left with { AfterACaptcha = left.AfterACaptcha - 1 }, true, null),
            _ => (null, false, null)
        };

    // False when the press itself fails: the browse then reads the wall as it stands. Once pressed the page is asked
    // for again whatever the answer: at the wall's own address, or never there, it does not say the wall still stands.
    private async Task<bool> PressAsync(BoundedPage page, string form, CancellationToken ct)
    {
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void onNavigated(object? sender, IFrame frame)
        {
            if (frame.ParentFrame is null)
            {
                answered.TrySetResult();
            }
        }

        // Before the press: a wait begun after it races the navigation.
        page.Playwright.FrameNavigated += onNavigated;
        try
        {
            await page.Main.Locator($"{form} button, {form} input[type='submit']")
                .First.ClickAsync();
            await Task.WhenAny(answered.Task, Task.Delay(TimeSpan.FromMilliseconds(navigationTimeoutMs), page.Time, ct));
            ct.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return false;
        }
        finally
        {
            page.Playwright.FrameNavigated -= onNavigated;
        }
    }

    // Null once the cookie that opens the page is set; else what kept it from being solved.
    private async Task<string?> SolveAsync(BoundedPage page, string captchaUrl, CancellationToken ct)
    {
        var guarded = page.Url;

        // Camoufox generates its own user agent.
        var userAgent = await page.EvaluateAsync<string>("navigator.userAgent");
        var solution = await solver!.SolveDataDomeAsync(new DataDomeCaptchaRequest(guarded, captchaUrl, userAgent), ct);
        if (solution is not { Success: true, Cookie: { Length: > 0 } cookie })
        {
            return $"The captcha could not be solved: {solution.ErrorMessage ?? "the solver gave no answer"}.";
        }

        await SetCookieAsync(page.Playwright.Context, new Uri(guarded), cookie);
        return null;
    }

    // Into the solving page's own context: a cookie solved for a person's tab is that person's alone. The solver
    // may give the whole header the vendor answered with, whose attributes are no part of the value.
    private static Task SetCookieAsync(IBrowserContext context, Uri site, string cookie)
    {
        var pair = cookie.Split(';', 2)[0].Split('=', 2);
        return context.AddCookiesAsync(
        [
            new Cookie
            {
                Name = pair.Length > 1 ? pair[0].Trim() : "datadome",
                Value = pair[^1].Trim(),
                Domain = site.Host,
                Path = "/",
                Secure = site.Scheme == "https",
                HttpOnly = true
            }
        ]);
    }
}
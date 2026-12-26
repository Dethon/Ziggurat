using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A picture is fetched from inside the page, by scripts that wait on its server: one that takes the request and
// never answers it held the tab until the call's own deadline, on a page that was alive all the while.
[Collection(PlaywrightCollections.IsolatedSessionsG)]
public class SilentImageServerTests(IsolatedSessionBrowserFixture fixture)
{
    [SkippableFact]
    public async Task APictureWhoseServerNeverAnswers_IsToldAsNeverLoaded()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await using var browser = await TestPlaywright.Camoufox(fixture.WsEndpoint!)();
        var context = await browser.NewContextAsync();
        await context.RouteAsync("https://silent-image.test/**", route =>
            new Uri(route.Request.Url).AbsolutePath == "/chart.png"
                ? Task.CompletedTask
                : route.FulfillAsync(new() { ContentType = "text/html", Body = "<!doctype html><body><img data-img-ref='i-1' src='/chart.png'></body>" }));
        var page = await context.NewPageAsync();
        await page.GotoAsync("https://silent-image.test/", new() { WaitUntil = WaitUntilState.DOMContentLoaded });

        var fetched = await ImageAcquisition
            .FetchAsync(new PlaywrightImageProbe(new(page, TimeProvider.System), patience: TimeSpan.FromMilliseconds(300)), "i-1")
            .WaitAsync(TimeSpan.FromMinutes(1));

        fetched.Status.ShouldBe(ImageFetchStatus.NeverLoaded);
    }
}
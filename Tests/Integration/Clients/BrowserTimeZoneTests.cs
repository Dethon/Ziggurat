using Domain.Contracts;
using Domain.Judgments;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// The browser reports the deployment's timezone, the one its address is in, so a site comparing the
// two sees one place; the language stays English (a user decision, 2026-12-04).
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class BrowserTimeZoneTests(IsolatedSessionBrowserFixture fixture)
{
    [SkippableFact]
    public async Task APage_SeesMadridTimeAndEnglish()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var host = $"https://timezone-{Guid.NewGuid():N}.test";
        await fixture.Browser.RouteOnContextAsync($"{host}/**", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = "<!DOCTYPE html><html><head><script>document.title = "
                   + "Intl.DateTimeFormat().resolvedOptions().timeZone + ' ' + navigator.language;"
                   + "</script></head><body><p>A page.</p></body></html>"
        }));

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var result = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{host}/") { Caller = JudgmentCaller.None });

            result.Title.ShouldBe("Europe/Madrid en-US");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}
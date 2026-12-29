using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// The browser reports the deployment's timezone, the one its address is in, so a site comparing the
// two sees one place; the language stays English (a user decision, 2026-12-04).
[Collection(PlaywrightCollections.IsolatedSessionsE)]
public class BrowserTimeZoneTests(IsolatedSessionBrowserFixture fixture)
{
    // Said by a handler of the page's own, so it is what a site reads and not what a script of ours does.
    [SkippableFact]
    public Task APage_SeesMadridTimeAndEnglish() => HermeticPage.WithMarkupAsync(
        fixture,
        """
        <button onclick="this.title = Intl.DateTimeFormat().resolvedOptions().timeZone + ' ' + navigator.language">Where</button>
        """,
        async (sessionId, _) => (await fixture.Browser.EvaluateOnSessionAsync<string>(
                sessionId, "() => { const button = document.querySelector('button'); button.click(); return button.title; }"))
            .ShouldBe("Europe/Madrid en-US"));
}
using System.Net;
using Shouldly;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Accounts;

// The signed-out pages as a browser meets them. Most often that browser is an installed app, which
// has no address bar and no Back button, so every page has to say what to do next on itself. The
// ceremonies these pages begin are PasskeyCeremoniesTests'.
public sealed class AccountsPagesTests
{
    // The likeliest reason a link no longer works is that it already did: whoever opened it holds a
    // passkey, and signing in is the way on — offered as a button, since nothing else on the page leads anywhere.
    [Fact]
    public async Task ALinkThatCanNoLongerBeUsed_OffersSignIn()
    {
        await using var server = await AccountsServer.StartAsync();

        var response = await server.Client().GetAsync("/accounts/enroll/not-a-link");

        response.StatusCode.ShouldBe(HttpStatusCode.Gone);
        (await response.Content.ReadAsStringAsync()).ShouldContain("href=\"/accounts/sign-in\"");
    }

    // The pages follow the theme the person chose in the chat when it is on the same host, before
    // anything is drawn, so they do not flash the other colours on the way in or out.
    [Fact]
    public async Task ThePages_TakeTheChosenThemeBeforeDrawing()
    {
        await using var server = await AccountsServer.StartAsync();

        var page = await PageAsync(server, "/accounts/sign-in");
        var script = await server.Client().GetStringAsync("/accounts/theme.js");

        page.IndexOf("/accounts/theme.js", StringComparison.Ordinal).ShouldBeLessThan(page.IndexOf("<body", StringComparison.Ordinal));
        script.ShouldContain("localStorage");
        page.ShouldContain("name=\"theme-color\"");
        page.ShouldContain("viewport-fit=cover");
    }

    // Drawn in the chat's own type, on every host the pages are served on: the apps' hosts have none of the
    // chat's files, and the session check stands before them for whoever is signed out.
    [Fact]
    public async Task ThePages_BringTheirOwnType()
    {
        await using var server = await AccountsServer.StartAsync();

        var page = await server.Client().GetAsync("/accounts/sign-in");
        var html = await page.Content.ReadAsStringAsync();
        var fonts = System.Text.RegularExpressions.Regex.Matches(html, @"url\((/accounts/fonts/[^)]+)\)").Select(m => m.Groups[1].Value).ToList();

        fonts.Count.ShouldBe(3);
        page.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("font-src 'self'");
        foreach (var font in fonts)
        {
            var served = await server.Client().GetAsync(font);
            served.StatusCode.ShouldBe(HttpStatusCode.OK, font);
            served.Content.Headers.ContentType!.MediaType.ShouldBe("font/woff2");
            (await served.Content.ReadAsByteArrayAsync())[..4].ShouldBe("wOF2"u8.ToArray());
        }

        (await server.Client().GetAsync("/accounts/fonts/other.woff2")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // Only a signed-in person's own page draws a picture, theirs. An enrollment page's address carries its
    // link's token, and it asks nothing of anybody else's host.
    [Fact]
    public async Task OnlyTheAccountPage_MayLoadAPicture()
    {
        await using var server = await AccountsServer.StartAsync();
        var link = await server.MintOperatorAsync("Fran");
        var session = await server.MintSessionAsync(link.UserId);

        var enrollment = await server.Client().GetAsync(link.Url);
        var account = await server.SignedIn(session).GetAsync("/accounts/account");

        enrollment.StatusCode.ShouldBe(HttpStatusCode.OK);
        enrollment.Headers.GetValues("Content-Security-Policy").Single().ShouldNotContain("img-src");
        account.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("img-src 'self' https:");
    }

    // The chat keeps a person's last conversations on the device. Sign-in is where a device changes
    // hands, so that page empties it; the name is the one the chat's own script opens.
    [Fact]
    public async Task TheSignInPage_EmptiesWhatTheChatKeptOnTheDevice()
    {
        await using var server = await AccountsServer.StartAsync();

        var page = await PageAsync(server, "/accounts/sign-in");
        var script = await server.Client().GetStringAsync("/accounts/signed-out.js");
        var chats = await File.ReadAllTextAsync(Path.Combine(
            TestHelpers.FindSolutionRoot(), "WebChat.Client", "wwwroot", "js", "last-visit.js"));

        page.ShouldContain("/accounts/signed-out.js");
        script.ShouldContain("deleteDatabase('webchat-last-visit')");
        chats.ShouldContain("const DATABASE = 'webchat-last-visit'");
    }

    private static async Task<string> PageAsync(AccountsServer server, string path)
    {
        var response = await server.Client().GetAsync(path);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }
}
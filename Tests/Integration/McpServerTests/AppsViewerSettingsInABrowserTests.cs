using System.Text.Json.Nodes;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A viewer's settings as a page in a browser has them: the library's two calls, whatever a page gives them,
// and what is reported of one that is refused.
public class AppsViewerSettingsInABrowserTests
{
    [Fact]
    public async Task APage_SavesWhatItsViewerPicks_AndReadsItBackAfterAReload()
    {
        await using var app = await OpenAsync();

        (await SaidAsync(app, "await apps.settings.get()")).ShouldBe("null");
        (await SaidAsync(app, "(await apps.settings.set({ low: 70, at: ['23:00', '¡sí! 🎉'] })) === undefined")).ShouldBe("true");
        await app.Page.ReloadAsync();
        // As the module has it too.
        JsonNode.DeepEquals(
            JsonNode.Parse(await SaidAsync(app, "await (await import('/_app/apps.mjs')).settings.get()")),
            JsonNode.Parse("""{"low":70,"at":["23:00","¡sí! 🎉"]}""")).ShouldBeTrue();

        await SaidAsync(app, "await apps.settings.set(null)");

        (await SaidAsync(app, "await apps.settings.get()")).ShouldBe("null");
        app.Violations.ShouldBeEmpty();
    }

    // What no JSON can say is refused as anything else is, never thrown as something of the browser's.
    [Theory]
    [InlineData("undefined")]
    [InlineData("(() => { const circle = {}; circle.self = circle; return circle; })()")]
    [InlineData("10n")]
    [InlineData("'secret-level'.repeat(2000)")]
    [InlineData("'secret-level 🎉'.slice(0, -1)")]
    public async Task ARefusedSave_IsACallError_ReportedWithNothingOfWhatWasPicked(string value)
    {
        await using var app = await OpenAsync();
        await SaidAsync(app, "await apps.settings.set('kept')");

        (await SaidAsync(app,
                $"await apps.settings.set({value}).catch(error => [error instanceof apps.CallError, error.name, error.operation, error.errorCode, error.retryable])"))
            .ShouldBe("""[true,"CallError","settings.set","invalid_argument",false]""");

        (await SaidAsync(app, "await apps.settings.get()")).ShouldBe("\"kept\"");
        var errors = "";
        await Eventually.Until(async () => (errors = await app.ErrorsAsync()).Contains("\"settings\""), "the refused save is reported");
        errors.ShouldContain("invalid_argument");
        errors.ShouldNotContain("secret");
        errors.ShouldNotContain("\"rejection\"");
    }

    private static Task<string> SaidAsync(AppInABrowser app, string expression) =>
        app.Page.EvaluateAsync<string>($"async () => JSON.stringify({expression}) ?? 'undefined'");

    private static async Task<AppInABrowser> OpenAsync()
    {
        var server = await AppsServer.StartAsync(s => s with { AppsDomain = "apps.localhost" });
        var id = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "freezer", "Freezer"));
        await server.CreateAsync(AppsServer.Her, "/freezer/index.html", "<!doctype html><html><body><p>Freezer</p></body></html>");
        await server.ExecAsync(AppsServer.Her, "/freezer", "./publish");
        return await AppInABrowser.AtAsync(server, server.Published("freezer", id));
    }
}
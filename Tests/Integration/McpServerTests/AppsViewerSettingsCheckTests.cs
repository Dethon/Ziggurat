using System.Net;
using System.Text.Json.Nodes;
using McpServerApps.Settings;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A check of an app whose viewers pick something: its page reads and saves as a real one does, in real
// Chromium, from what the app says a check starts with, and nothing of it is anybody's.
public class AppsViewerSettingsCheckTests : AppsNotificationsDriver
{
    private const string SavesAndReads =
        """
        const said = [JSON.stringify(await apps.settings.get())];
        await apps.settings.set({ low: 90 });
        said.push(JSON.stringify(await apps.settings.get()));
        await apps.settings.set(null);
        said.push(JSON.stringify(await apps.settings.get()));
        return said.join(' ');
        """;

    [Fact]
    public async Task ACheckedPage_StartsEachViewportFromTheAppsOwnFile_AndNobodysAreTouched()
    {
        var (server, host) = await CheckedAsync(SavesAndReads, """{ "low": 70 }""");
        await using var _ = server;
        await PickAsync(server, host);
        var kept = server.Store.ViewerSettingsFile((await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single());
        var before = await File.ReadAllTextAsync(kept);

        var (exit, stdout, report) = await CheckAsync(server, "--viewport 800x600 --viewport 390x844");

        exit.ShouldBe(0, stdout);
        report!["viewports"]!.AsArray().Select(v => v!["assertions"]![0]!["message"]!.GetValue<string>())
            .ShouldBe(Enumerable.Repeat("""{"low":70} {"low":90} null""", 2));
        (await File.ReadAllTextAsync(kept)).ShouldBe(before);
    }

    // Judged as a real one is, each viewport's minute its own; and a save that is refused shows. An app that says
    // nothing of a start starts from nothing, whatever she picked.
    [Fact]
    public async Task ACheckedSave_IsJudged_FromNothingWithoutAFile_AndOneRefusedShows()
    {
        var (server, host) = await CheckedAsync(
            """
            const codes = [JSON.stringify(await apps.settings.get())];
            for (const value of ['x'.repeat(2000), 1, 2]) {
              try { await apps.settings.set(value); codes.push('kept'); } catch (error) { codes.push(error.errorCode); }
            }
            return codes.join(' ') + ' ' + await apps.settings.get();
            """, settings: null,
            s => s with { ViewerSettings = s.ViewerSettings with { MaxBytes = 1000, PerSessionPerMinute = 2 } });
        await using var _ = server;
        await PickAsync(server, host);

        var (exit, stdout, report) = await CheckAsync(server, "--viewport 800x600 --viewport 390x844");

        exit.ShouldBe(0, stdout);
        foreach (var viewport in report!["viewports"]!.AsArray())
        {
            viewport!["assertions"]![0]!["message"]!.GetValue<string>().ShouldBe("null invalid_argument kept rate_limited 1");
            viewport["failedRequests"]!.AsArray().Select(failed => failed!["status"]!.GetValue<int>()).ShouldBe([400, 429]);
        }

        File.Exists(server.Store.ErrorsFile((await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single()))
            .ShouldBeFalse();
    }

    // What a real page's save would refuse is no start for a check, which says so before it opens anything.
    [Theory]
    [InlineData("not json")]
    [InlineData("too large")]
    public async Task AFileThatCouldNeverBeSaved_IsNamed_AndNothingIsChecked(string file)
    {
        var (server, _) = await CheckedAsync(SavesAndReads, file == "too large" ? $"\"{new string('x', 1000)}\"" : file,
            s => s with { ViewerSettings = s.ViewerSettings with { MaxBytes = 1000 } });
        await using var running = server;

        var ran = await server.ExecAsync(AppsServer.Her, "/freezer", "./check");

        ran["exitCode"]!.GetValue<int>().ShouldBe(1);
        ran["stderr"]!.GetValue<string>().ShouldContain("checks/settings.json");
        ran["stderr"]!.GetValue<string>().ShouldContain("1000 bytes");
        ran["stdout"]!.GetValue<string>().ShouldBeEmpty();
    }

    // What she picks for herself on the served app.
    private static async Task PickAsync(AppsServer server, string host) =>
        (await server.PostAsync(host, "/_settings/set", "\"her real one\"", server.SessionFor(AppsServer.Her, host)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

    private async Task<(AppsServer Server, string Host)> CheckedAsync(
        string assertion, string? settings, Func<AppsSettings, AppsSettings>? configure = null)
    {
        var (server, id) = await PublishedAsync(s =>
        {
            var generous = s with { Checks = s.Checks with { Deadline = TimeSpan.FromMinutes(2) } };
            return configure?.Invoke(generous) ?? generous;
        });
        await server.CreateAsync(AppsServer.Her, "/freezer/index.html",
            """<!doctype html><html lang="en"><head><title>Freezer</title></head><body><h1>Freezer</h1></body></html>""",
            overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/freezer/checks/settings.js", assertion);
        if (settings is not null)
        {
            await server.CreateAsync(AppsServer.Her, "/freezer/checks/settings.json", settings);
        }

        return (server, server.Published("freezer", id));
    }

    private static async Task<(int Exit, string Stdout, JsonNode? Report)> CheckAsync(AppsServer server, string viewports)
    {
        var ran = await server.ExecAsync(AppsServer.Her, "/freezer", $"./check {viewports}");
        return (ran["exitCode"]!.GetValue<int>(), ran["stdout"]!.GetValue<string>() + ran["stderr"]!.GetValue<string>(),
            JsonNode.Parse(await server.ReadWholeAsync(AppsServer.Her, "/freezer/.checks/latest/report.json")));
    }
}
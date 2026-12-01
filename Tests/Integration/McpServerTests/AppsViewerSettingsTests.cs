using System.Net;
using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// What a viewer picks in a built app: one value for each person and app, which their page reads and saves
// and nobody else is shown. Driven over the origin as the client library drives it.
public class AppsViewerSettingsTests : AppsNotificationsDriver
{
    [Fact]
    public async Task EachViewer_ReadsBackTheirOwn_AndNobodyElses()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var (hers, his) = (server.SessionFor(AppsServer.Her, host), server.SessionFor(AppsServer.Him, host));

        (await ValueAsync(server, host, hers)).ShouldBe("null");
        (await SetAsync(server, host, """{"low":70}""", hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ValueAsync(server, host, his)).ShouldBe("null");
        (await SetAsync(server, host, """{"low":90}""", his)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ValueAsync(server, host, hers)).ShouldBe("""{"low":70}""");
        // Every device of theirs, since it is the person's and not the session's.
        (await ValueAsync(server, host, server.SessionFor(AppsServer.Him, host))).ShouldBe("""{"low":90}""");
    }

    [Fact]
    public async Task TheyOutliveARestart_AndSavingNullForgetsThem()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await SetAsync(server, host, "\"first\"", hers);
        await SetAsync(server, host, "\"second\"", hers);
        var app = (await server.Store.FindAsync(id, CancellationToken.None))!;

        // On disk and nowhere else, so another server over the same volume reads it.
        (await File.ReadAllTextAsync(server.Store.ViewerSettingsFile(app))).ShouldContain("second");
        (await File.ReadAllTextAsync(server.Store.ViewerSettingsFile(app))).ShouldNotContain("first");

        (await SetAsync(server, host, "null", hers)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ValueAsync(server, host, hers)).ShouldBe("null");
        (await File.ReadAllTextAsync(server.Store.ViewerSettingsFile(app))).ShouldNotContain("second");
    }

    // Saved at once by many, each is kept: they are in one file, rewritten whole.
    [Fact]
    public async Task SavedAtTheSameMoment_NobodysIsLost()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var (hers, his) = (server.SessionFor(AppsServer.Her, host), server.SessionFor(AppsServer.Him, host));

        for (var round = 0; round < 10; round++)
        {
            await Task.WhenAll(SetAsync(server, host, $"\"hers {round}\"", hers), SetAsync(server, host, $"\"his {round}\"", his));

            (await ValueAsync(server, host, hers)).ShouldBe($"\"hers {round}\"");
            (await ValueAsync(server, host, his)).ShouldBe($"\"his {round}\"");
        }
    }

    // The author's preview has its own, so trying a draft never changes what the published app and its script read.
    [Fact]
    public async Task ThePreviews_AreTheAuthorsAndApartFromThePublishedApps()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var (published, preview) = (server.Published("freezer", id), server.Preview("freezer", id));
        var (onPublished, onPreview) = (server.SessionFor(AppsServer.Her, published), server.SessionFor(AppsServer.Her, preview));
        await SetAsync(server, published, "\"real\"", onPublished);

        (await ValueAsync(server, preview, onPreview)).ShouldBe("null");
        await SetAsync(server, preview, "\"draft\"", onPreview);

        (await ValueAsync(server, published, onPublished)).ShouldBe("\"real\"");
        (await ValueAsync(server, preview, onPreview)).ShouldBe("\"draft\"");
    }

    // Only one JSON value within its bound is kept, and what is refused leaves what was there.
    [Fact]
    public async Task WhatIsNoJson_OrTooLarge_IsRefused_AndTheOldValueStays()
    {
        var (server, id) = await PublishedAsync(s => s with { ViewerSettings = s.ViewerSettings with { MaxBytes = 1000 } });
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        (await SetAsync(server, host, $"\"{new string('x', 998)}\"", hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await SetAsync(server, host, "\"kept\"", hers);

        string[] refused =
        [
            "", "not json", "1 2", """{"a":1,"a":2}""", $"\"{new string('x', 999)}\"", $"\"{new string('€', 400)}\"",
            "\"cut \\ud83c\"", new string('[', 33) + new string(']', 33)
        ];
        foreach (var value in refused)
        {
            await ShouldBeAsync(await SetAsync(server, host, value, hers), HttpStatusCode.BadRequest, "invalid_argument");
        }

        (await ValueAsync(server, host, hers)).ShouldBe("\"kept\"");
    }

    // A read names nothing, so no page can ask for somebody else's.
    [Theory]
    [InlineData("""{"person":"user-him"}""")]
    [InlineData("[]")]
    [InlineData("")]
    public async Task AReadThatNamesAnything_IsRefused(string body)
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);

        var answer = await server.PostAsync(host, "/_settings/get", body, server.SessionFor(AppsServer.Her, host));

        await ShouldBeAsync(answer, HttpStatusCode.BadRequest, "invalid_argument");
    }

    // Whoever may not open the app, another app's page, and what is no operation all get the one answer.
    [Fact]
    public async Task AnybodyElse_GetsTheOneNotFound_AndSavesNothing()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        var his = server.SessionFor(AppsServer.Him, host);

        HttpResponseMessage[] answers =
        [
            await SetAsync(server, host, "1", session: null),
            await SetAsync(server, host, "1", his),
            await server.PostAsync(host, "/_settings/set", "1", hers, origin: $"https://{server.Published("other", "abc123")}"),
            await server.PostAsync(host, "/_settings/remove", "{}", hers),
            await server.PostAsync(host, "/_settings/", "{}", hers)
        ];

        answers.ShouldAllBe(answer => answer.StatusCode == HttpStatusCode.NotFound);
        File.Exists(server.Store.ViewerSettingsFile((await server.Store.FindAsync(id, CancellationToken.None))!)).ShouldBeFalse();
    }

    [Fact]
    public async Task APageSavingInALoop_IsStopped_AndMayStillRead()
    {
        var (server, id) = await PublishedAsync(s => s with { ViewerSettings = s.ViewerSettings with { PerSessionPerMinute = 2 } });
        await using var _ = server;
        var host = server.Published("freezer", id);
        var hers = server.SessionFor(AppsServer.Her, host);
        await SetAsync(server, host, "1", hers);
        await SetAsync(server, host, "2", hers);

        await ShouldBeAsync(await SetAsync(server, host, "3", hers), HttpStatusCode.TooManyRequests, "rate_limited");

        (await ValueAsync(server, host, hers)).ShouldBe("2");
    }

    // Beside the repository: in nothing the app's author lists, reads, publishes or spends, and never cached.
    [Fact]
    public async Task TheyAreInNothingOfTheApps_AndAnsweredUncached()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var app = (await server.Store.FindAsync(id, CancellationToken.None))!;
        var (size, listed) = (server.Store.SizeOf(app), await server.GlobAsync(AppsServer.Her, "**", "/freezer"));
        var his = server.SessionFor(AppsServer.Him, host);

        (await SetAsync(server, host, "\"his secret level\"", his)).Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await GetAsync(server, host, his)).Headers.CacheControl!.NoStore.ShouldBeTrue();

        server.Store.SizeOf(app).ShouldBe(size);
        (await server.GlobAsync(AppsServer.Her, "**", "/freezer")).ShouldBe(listed);
        Directory.EnumerateFiles(server.Store.Repository(app).WorkTree, "*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("secret level")).ShouldBeEmpty();
        (await (await server.GetAsync(host, "/_app/sw.js", his)).Content.ReadAsStringAsync()).ShouldContain("'/_settings/'");
    }

    // A refused save's report has room for its envelope and nothing of what was picked; another member's keeps
    // the code alone.
    [Fact]
    public async Task ARefusedSavesReport_HoldsOnlyItsEnvelope_AndAnotherMembersOnlyItsCode()
    {
        var (server, id) = await PublishedAsync();
        await using var _ = server;
        var host = server.Published("freezer", id);
        server.Spaces.Share(AppsServer.Her.TenantId, id);
        var his = server.SessionFor(AppsServer.Him, host);
        static string report(string kind, bool withValue = false)
        {
            var settings = new JsonObject
            {
                ["envelope"] = new JsonObject { ["errorCode"] = "rate_limited", ["message"] = "his-words", ["hint"] = "his-hint" }
            };
            if (withValue)
            {
                settings["value"] = "secret";
            }

            return new JsonObject { ["kind"] = kind, ["message"] = "his-words", ["route"] = "/", ["settings"] = settings }.ToJsonString();
        }

        (await server.ReportAsync(host, report("settings", withValue: true), his)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await server.ReportAsync(host, report("error"), his)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await server.ReportAsync(host, report("settings"), his)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var errors = await server.ReadAsync(AppsServer.Her, "/freezer/errors");
        errors.ShouldContain("\"settings\"");
        errors.ShouldContain("rate_limited");
        errors.ShouldNotContain("his-");
        errors.ShouldNotContain("secret");
        errors.ShouldNotContain("\"name\"");
    }

    private static Task<HttpResponseMessage> GetAsync(AppsServer server, string host, string? session) =>
        server.PostAsync(host, "/_settings/get", "{}", session);

    private static Task<HttpResponseMessage> SetAsync(AppsServer server, string host, string value, string? session) =>
        server.PostAsync(host, "/_settings/set", value, session);

    private static async Task<string> ValueAsync(AppsServer server, string host, string session)
    {
        var answer = await GetAsync(server, host, session);
        var body = await answer.Content.ReadAsStringAsync();
        answer.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!.AsObject().ShouldHaveSingleItem().Value?.ToJsonString() ?? "null";
    }
}
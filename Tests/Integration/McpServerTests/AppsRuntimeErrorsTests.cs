using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// When a person says an app is broken on their phone, the agent reads why: the client library posts each
// runtime error to /_errors on the app's origin, and the apps server keeps the newest of them per app,
// shown read-only at /apps/<slug>/errors newest first. Who reported, when, from which browser and on
// which origin is the server's word; only what went wrong is the page's, held to a strict shape.
public sealed class AppsRuntimeErrorsTests : IAsyncLifetime
{
    private AppsServer _apps = null!;
    private string _id = null!;

    private const string Uncaught =
        """{"kind":"error","message":"TypeError: rows is undefined","stack":"draw@/main.js:3:7","route":"/today"}""";

    public async Task InitializeAsync()
    {
        _apps = await AppsServer.StartAsync();
        _id = AppsServer.IdIn(await _apps.AppAsync(AppsServer.Her, "glucose"));
        await _apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Glucose</h1>");
        await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
    }

    public async Task DisposeAsync() => await _apps.DisposeAsync();

    [Fact]
    public async Task AViewersReport_IsKept_WithWhoWhenAndWhereStampedByTheServer()
    {
        var host = _apps.Published("glucose", _id);

        using var reported = await _apps.ReportAsync(host, Uncaught, _apps.SessionFor(AppsServer.Her, host),
            userAgent: "Mozilla/5.0 (Linux; Android 15) Pixel");

        reported.StatusCode.ShouldBe(HttpStatusCode.NoContent, await reported.Content.ReadAsStringAsync());
        var entry = (await EntriesAsync()).ShouldHaveSingleItem();
        entry["kind"]!.GetValue<string>().ShouldBe("error");
        entry["message"]!.GetValue<string>().ShouldBe("TypeError: rows is undefined");
        entry["stack"]!.GetValue<string>().ShouldBe("draw@/main.js:3:7");
        entry["route"]!.GetValue<string>().ShouldBe("/today");
        entry["userAgent"]!.GetValue<string>().ShouldBe("Mozilla/5.0 (Linux; Android 15) Pixel");
        entry["viewer"]!.GetValue<string>().ShouldBe(AppsServer.Her.UserId);
        entry["origin"]!.GetValue<string>().ShouldBe("published");
        DateTimeOffset.Parse(entry["time"]!.GetValue<string>()).ShouldBe(_apps.Clock.GetUtcNow(), TimeSpan.FromMinutes(1));
    }

    // Only a signed-in viewer of that app reports, and only on it, from a page of this very origin: nobody,
    // a member who may not open the app, a session of another of her apps, and another origin's page (sibling
    // apps share the apps domain, so this origin's cookie rides along) are the one 404 a page gets, and
    // nothing is kept anywhere.
    [Fact]
    public async Task AReportByNobodyByAStrangerFromAnotherAppsSessionOrAnotherOriginsPage_IsTheOne404_AndKeptNowhere()
    {
        var other = AppsServer.IdIn(await _apps.AppAsync(AppsServer.Her, "meals", name: "Meals"));
        await _apps.CreateAsync(AppsServer.Her, "/meals/index.html", "<h1>Meals</h1>");
        await _apps.ExecAsync(AppsServer.Her, "/meals", "./publish");
        var host = _apps.Published("glucose", _id);
        var page = await _apps.GetAsync(host, "/missing.css", _apps.SessionFor(AppsServer.Him, host));

        using var signedOut = await _apps.ReportAsync(host, Uncaught, session: null);
        using var stranger = await _apps.ReportAsync(host, Uncaught, _apps.SessionFor(AppsServer.Him, host));
        using var otherApps = await _apps.ReportAsync(host, Uncaught, _apps.SessionFor(AppsServer.Her, _apps.Published("meals", other)));
        using var foreign = await _apps.ReportAsync(host, Uncaught, _apps.SessionFor(AppsServer.Her, host),
            origin: $"https://other-abc123.{AppsServer.AppsDomain}");

        foreach (var answer in new[] { signedOut, stranger, otherApps })
        {
            answer.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await answer.Content.ReadAsStringAsync()).ShouldBe(await page.Content.ReadAsStringAsync());
        }

        foreign.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _apps.GlobAsync(AppsServer.Her, "**/errors")).ShouldBeEmpty();
    }

    // The shape is the server's, never the page's: a field it does not name, a kind it does not know, an
    // oversized message or stack, a route carrying a query, or a body past the cap is refused whole.
    private static readonly string[] _outsideTheShape =
    [
        """{"kind":"error","message":"m","route":"/","viewer":"user-him"}""",
        """{"kind":"panic","message":"m","route":"/"}""",
        // A background script's is this server's alone to say.
        """{"kind":"background","message":"m","route":"/"}""",
        """{"kind":"error","message":"m","route":"/","background":{"ended":"threw","commit":"x"}}""",
        """{"kind":"error","route":"/"}""",
        """{"kind":"error","message":"m","route":"/?glucose=180"}""",
        """{"kind":"read","message":"m","route":"/"}""",
        """{"kind":"error","message":"m","route":"/","read":{"operation":"query","path":"/sugary","envelope":{"errorCode":"permission_denied","message":"no"}}}""",
        """{"kind":"read","message":"m","route":"/","read":{"operation":"write","path":"/sugary","envelope":{"errorCode":"permission_denied","message":"no"}}}""",
        """{"kind":"read","message":"m","route":"/","read":{"operation":"query","path":"/sugary","envelope":{"errorCode":"made_up","message":"no"}}}""",
        """{"kind":"ask","message":"m","route":"/"}""",
        """{"kind":"error","message":"m","route":"/","ask":{"envelope":{"errorCode":"invalid_reply","message":"no"}}}""",
        """{"kind":"ask","message":"m","route":"/","ask":{"envelope":{"errorCode":"invalid_reply","message":"no","reply":"Twelve grams."}}}""",
        """{"kind":"ask","message":"m","route":"/","ask":{"text":"How many carbs?","envelope":{"errorCode":"invalid_reply","message":"no"}}}""",
        """{"kind":"ask","message":"m","route":"/","ask":{"envelope":{"errorCode":"made_up","message":"no"}}}""",
        """{"kind":"write","message":"m","route":"/"}""",
        """{"kind":"error","message":"m","route":"/","write":{"operation":"run","path":"/ha/light.kitchen/turn_on","envelope":{"errorCode":"permission_denied","message":"no"}}}""",
        """{"kind":"write","message":"m","route":"/","write":{"operation":"read","path":"/notes/a.md","envelope":{"errorCode":"permission_denied","message":"no"}}}""",
        """{"kind":"write","message":"m","route":"/","write":{"operation":"create","path":"/notes/a.md","content":"her lentils","envelope":{"errorCode":"permission_denied","message":"no"}}}""",
        """{"kind":"write","message":"m","route":"/","write":{"operation":"create","path":"/notes/a.md","destination":"/notes/b.md","envelope":{"errorCode":"permission_denied","message":"no"}}}""",
        """{"kind":"write","message":"m","route":"/","write":{"operation":"move","path":"/notes/a.md","destination":"notes/b.md","envelope":{"errorCode":"permission_denied","message":"no"}}}""",
        """{"kind":"write","message":"m","route":"/","write":{"operation":"run","path":"/ha/light.kitchen/turn_on","envelope":{"errorCode":"made_up","message":"no"}}}""",
        "[1,2,3]",
    ];

    // One published app for every body: a refused report keeps nothing, which each is held to.
    [Fact]
    public async Task AReportOutsideTheShape_IsRefused_AndNotKept()
    {
        var host = _apps.Published("glucose", _id);

        foreach (var body in _outsideTheShape)
        {
            using var answer = await _apps.ReportAsync(host, body, _apps.SessionFor(AppsServer.Her, host));

            answer.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
            (await _apps.GlobAsync(AppsServer.Her, "**/errors")).ShouldBeEmpty(body);
        }
    }

    [Theory]
    [InlineData("message", AppErrorReport.MaxMessage)]
    [InlineData("stack", AppErrorReport.MaxStack)]
    [InlineData("route", AppErrorReport.MaxRoute)]
    public async Task AFieldPastItsCap_IsRefused_AndOneAtItsCapIsKept(string field, int cap)
    {
        var host = _apps.Published("glucose", _id);
        var session = _apps.SessionFor(AppsServer.Her, host);
        string body(int length) => new JsonObject
        {
            ["kind"] = "error", ["message"] = "m", ["route"] = "/", [field] = field == "route" ? "/" + new string('a', length - 1) : new string('a', length)
        }.ToJsonString();

        using var over = await _apps.ReportAsync(host, body(cap + 1), session);
        using var at = await _apps.ReportAsync(host, body(cap), session);

        over.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        at.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await EntriesAsync()).ShouldHaveSingleItem()[field]!.GetValue<string>().Length.ShouldBe(cap);
    }

    // A failed or refused read says what was asked and what the household answered; the envelope's
    // retryability is this side's taxonomy's, whatever the page sent.
    [Fact]
    public async Task ARefusedRead_IsKept_WithItsPathAndEnvelope()
    {
        var host = _apps.Published("glucose", _id);

        using var reported = await _apps.ReportAsync(host,
            """{"kind":"read","message":"Not in reads","route":"/","read":{"operation":"read","path":"/vault/a.md","envelope":{"errorCode":"transient_dependency","message":"Not in reads","hint":"Add /vault","retryable":false}}}""",
            _apps.SessionFor(AppsServer.Her, host));

        reported.StatusCode.ShouldBe(HttpStatusCode.NoContent, await reported.Content.ReadAsStringAsync());
        var read = (await EntriesAsync()).ShouldHaveSingleItem()["read"]!;
        read["operation"]!.GetValue<string>().ShouldBe("read");
        read["path"]!.GetValue<string>().ShouldBe("/vault/a.md");
        read["envelope"]!["errorCode"]!.GetValue<string>().ShouldBe("transient_dependency");
        read["envelope"]!["hint"]!.GetValue<string>().ShouldBe("Add /vault");
        read["envelope"]!["retryable"]!.GetValue<bool>().ShouldBeTrue();
    }

    // A failed or refused write says which write it was — its operation, its path and a move's destination —
    // and how the household answered; the envelope's retryability is this side's taxonomy's.
    [Fact]
    public async Task ARefusedWrite_IsKept_WithItsOperationPathsAndEnvelope()
    {
        var host = _apps.Published("glucose", _id);

        using var reported = await _apps.ReportAsync(host,
            """{"kind":"write","message":"No write pattern covers /notes/done.md","route":"/","write":{"operation":"move","path":"/notes/lists/todo.md","destination":"/notes/done.md","envelope":{"errorCode":"permission_denied","message":"No write pattern covers /notes/done.md","hint":"Add it to writes","retryable":true}}}""",
            _apps.SessionFor(AppsServer.Her, host));

        reported.StatusCode.ShouldBe(HttpStatusCode.NoContent, await reported.Content.ReadAsStringAsync());
        var entry = (await EntriesAsync()).ShouldHaveSingleItem();
        entry["kind"]!.GetValue<string>().ShouldBe("write");
        entry["message"]!.GetValue<string>().ShouldBe("No write pattern covers /notes/done.md");
        var write = entry["write"]!;
        write["operation"]!.GetValue<string>().ShouldBe("move");
        write["path"]!.GetValue<string>().ShouldBe("/notes/lists/todo.md");
        write["destination"]!.GetValue<string>().ShouldBe("/notes/done.md");
        write["envelope"]!["errorCode"]!.GetValue<string>().ShouldBe("permission_denied");
        write["envelope"]!["message"]!.GetValue<string>().ShouldBe("No write pattern covers /notes/done.md");
        write["envelope"]!["hint"]!.GetValue<string>().ShouldBe("Add it to writes");
        write["envelope"]!["retryable"]!.GetValue<bool>().ShouldBeFalse();
    }

    // A failed ask says how the ask was answered — the envelope's code, message and hint — and never what it
    // asked or what came back: its text and any reply stay in the page.
    [Fact]
    public async Task AFailedAsk_IsKept_WithItsEnvelope()
    {
        var host = _apps.Published("glucose", _id);
        using var response = await _apps.ReportAsync(host,
            """{"kind":"ask","message":"The assistant's answer was not JSON in the shape this app asked for.","route":"/","ask":{"envelope":{"errorCode":"invalid_reply","message":"The assistant's answer was not JSON in the shape this app asked for.","hint":"Show that the answer could not be read."}}}""",
            _apps.SessionFor(AppsServer.Her, host));

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync());
        var entry = (await EntriesAsync()).ShouldHaveSingleItem();
        entry["kind"]!.GetValue<string>().ShouldBe("ask");
        entry["message"]!.GetValue<string>().ShouldContain("not JSON");
        var envelope = entry["ask"]!["envelope"]!;
        envelope["errorCode"]!.GetValue<string>().ShouldBe("invalid_reply");
        envelope["hint"]!.GetValue<string>().ShouldBe("Show that the answer could not be read.");
        envelope["retryable"]!.GetValue<bool>().ShouldBeFalse();
    }

    // What people met reaches a turn that never asked for it (three apps on prod had errors newer than their
    // last publish, read by nobody, 2026-12-20): a publish says how many arrived on the version it replaces,
    // of which kinds, when the newest did and where they are. What came before that version was served,
    // and what the preview's pages reported, are not that version's; one with nothing to say says nothing.
    [Fact]
    public async Task APublish_SaysWhatPeopleMetOnTheVersionItReplaces_NotWhatCameBeforeIt_NorWhatThePreviewReported()
    {
        var host = _apps.Published("glucose", _id);
        var preview = _apps.Preview("glucose", _id);
        await ReportedAsync(host, """{"kind":"error","message":"before","route":"/"}""");
        await _apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Glucose, again</h1>", overwrite: true);
        var first = await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        await ReportedAsync(host, Uncaught);
        await ReportedAsync(host, """{"kind":"rejection","message":"m","route":"/"}""");
        await ReportedAsync(host, Uncaught);
        await ReportedAsync(preview, Uncaught);

        var unchanged = await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        await _apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Glucose, fixed</h1>", overwrite: true);
        var fixing = await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var after = await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        var newest = DateTimeOffset.Parse((await EntriesAsync())[1]["time"]!.GetValue<string>()).UtcDateTime;
        Stdout(first).ShouldContain("people met 1 runtime error on the version this replaced (1 error; ");
        Stdout(unchanged).ShouldEndWith(
            $"people met 3 runtime errors on the served version (2 error, 1 rejection; the newest at {newest:yyyy-MM-dd HH:mm}Z): read /glucose/errors\n");
        Stdout(fixing).ShouldStartWith("published ");
        Stdout(fixing).ShouldEndWith(
            $"people met 3 runtime errors on the version this replaced (2 error, 1 rejection; the newest at {newest:yyyy-MM-dd HH:mm}Z): read /glucose/errors\n");
        Stdout(after).ShouldNotContain("runtime error");
    }

    // A machine resynced sets its clock back a second or two, now and then: what was met on the served version
    // then reads as older than it, and what was met on the one before as newer. Neither moves to the other.
    [Fact]
    public async Task AClockSetBack_MovesNoErrorFromTheVersionItWasMetOn()
    {
        var clock = new SteppedWallClock();
        await using var apps = await AppsServer.StartAsync(
            services: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        var host = apps.Published("glucose", AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "glucose")));
        await apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Glucose</h1>");
        await apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        clock.StepWall(TimeSpan.FromSeconds(-3));
        using var reported = await apps.ReportAsync(host, Uncaught, apps.SessionFor(AppsServer.Her, host));
        reported.StatusCode.ShouldBe(HttpStatusCode.NoContent, await reported.Content.ReadAsStringAsync());

        var served = await apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        await apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Glucose, fixed</h1>", overwrite: true);
        clock.StepWall(TimeSpan.FromSeconds(-3));
        await apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var after = await apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        Stdout(served).ShouldContain("people met 1 runtime error on the served version (1 error; ");
        Stdout(after).ShouldNotContain("runtime error");
    }

    // The file keeps the newest Errors:Kept: full of what the served version met, it may have dropped more.
    [Fact]
    public async Task APublish_OfAnAppWhoseErrorsFilledTheirFile_SaysAtLeastThatMany()
    {
        await using var apps = await AppsServer.StartAsync(s => s with { Errors = s.Errors with { Kept = 3 } });
        var host = apps.Published("glucose", AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "glucose")));
        await apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Glucose</h1>");
        await apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        foreach (var n in Enumerable.Range(1, 4))
        {
            using var reported = await apps.ReportAsync(
                host, $$"""{"kind":"error","message":"error {{n}}","route":"/"}""", apps.SessionFor(AppsServer.Her, host));
            reported.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var published = await apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");

        Stdout(published).ShouldContain("people met at least 3 runtime errors on the served version (3 error; ");
    }

    private async Task ReportedAsync(string host, string body)
    {
        using var reported = await _apps.ReportAsync(host, body, _apps.SessionFor(AppsServer.Her, host));
        reported.StatusCode.ShouldBe(HttpStatusCode.NoContent, await reported.Content.ReadAsStringAsync());
    }

    private static string Stdout(JsonNode exec) => exec["stdout"]!.GetValue<string>();

    // The newest Errors:Kept are kept, newest first; an older one drops as a newer arrives.
    [Fact]
    public async Task OnlyTheNewestKeptAreKept_NewestFirst()
    {
        await using var apps = await AppsServer.StartAsync(s => s with { Errors = s.Errors with { Kept = 3 } });
        var id = AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "glucose"));
        var host = apps.Preview("glucose", id);
        var session = apps.SessionFor(AppsServer.Her, host);

        foreach (var n in Enumerable.Range(1, 5))
        {
            using var reported = await apps.ReportAsync(host, $$"""{"kind":"error","message":"error {{n}}","route":"/"}""", session);
            reported.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await EntriesAsync(apps)).Select(e => e["message"]!.GetValue<string>()).ShouldBe(["error 5", "error 4", "error 3"]);
    }

    // One broken loop cannot flood the server: a session past its reports a minute is answered 429 and
    // its reports are dropped until the minute is out.
    [Fact]
    public async Task ASessionPastItsReportsAMinute_IsAnswered429_AndDropped()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Parse("2026-11-25T10:00:00Z"));
        await using var apps = await AppsServer.StartAsync(
            s => s with { Errors = s.Errors with { PerSessionPerMinute = 2 } },
            services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)));
        var id = AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "glucose"));
        var host = apps.Preview("glucose", id);
        var session = apps.SessionFor(AppsServer.Her, host);
        var another = apps.SessionFor(AppsServer.Her, host);

        var answers = new List<HttpStatusCode>();
        foreach (var n in Enumerable.Range(1, 3))
        {
            using var reported = await apps.ReportAsync(host, $$"""{"kind":"error","message":"loop {{n}}","route":"/"}""", session);
            answers.Add(reported.StatusCode);
        }

        using var otherSession = await apps.ReportAsync(host, """{"kind":"error","message":"elsewhere","route":"/"}""", another);
        clock.Advance(TimeSpan.FromMinutes(1));
        using var nextMinute = await apps.ReportAsync(host, """{"kind":"error","message":"loop 4","route":"/"}""", session);

        answers.ShouldBe([HttpStatusCode.NoContent, HttpStatusCode.NoContent, HttpStatusCode.TooManyRequests]);
        otherSession.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        nextMinute.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await EntriesAsync(apps)).Select(e => e["message"]!.GetValue<string>()).ShouldBe(["loop 4", "elsewhere", "loop 2", "loop 1"]);
    }

    // The errors are the server's: listed beside the app's files, read like any text file, never written,
    // edited, moved or deleted by the agent, never committed, and spending nothing of the app's quota.
    [Fact]
    public async Task TheErrorsFile_IsListedAndRead_ButNeverWrittenCommittedOrCounted()
    {
        var host = _apps.Published("glucose", _id);
        var app = (await _apps.Store.FindAsync(_id, CancellationToken.None))!;
        var before = _apps.Store.SizeOf(app);
        using var reported = await _apps.ReportAsync(host, Uncaught, _apps.SessionFor(AppsServer.Her, host));

        (await _apps.GlobAsync(AppsServer.Her, "*", "/glucose")).ShouldContain("/glucose/errors");
        var refusals = new[]
        {
            await _apps.CreateAsync(AppsServer.Her, "/glucose/errors", "[]", overwrite: true),
            await _apps.CallAsync("fs_edit", new Dictionary<string, object?>
            {
                ["path"] = "/glucose/errors",
                ["edits"] = new[] { new { oldString = "rows", newString = "data" } }
            }, AppsServer.TurnOf(AppsServer.Her)),
            await _apps.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/glucose/errors" }, AppsServer.TurnOf(AppsServer.Her)),
            await _apps.CallAsync("fs_move", new Dictionary<string, object?>
            {
                ["sourcePath"] = "/glucose/errors", ["destinationPath"] = "/glucose/kept.txt"
            }, AppsServer.TurnOf(AppsServer.Her))
        };

        refusals.ShouldAllBe(refused => refused["errorCode"]!.GetValue<string>() == "permission_denied");
        (await EntriesAsync()).ShouldHaveSingleItem()["message"]!.GetValue<string>().ShouldBe("TypeError: rows is undefined");
        _apps.Store.SizeOf(app).ShouldBe(before);
        await _apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<h1>Glucose, again</h1>", overwrite: true);
        await _apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        (await _apps.GetAsync(host, "/errors", _apps.SessionFor(AppsServer.Her, host))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // The operator sees a household's broken app where every household error is seen: an ErrorEvent under
    // the app's own household, never one the page named.
    [Fact]
    public async Task AReport_IsAHouseholdErrorTheOperatorSees()
    {
        var metrics = new Tests.Unit.RecordingMetricsPublisher();
        await using var apps = await AppsServer.StartAsync(services: services => services.AddSingleton<IMetricsPublisher>(metrics));
        var id = AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "glucose"));
        var host = apps.Preview("glucose", id);

        using var reported = await apps.ReportAsync(host, Uncaught, apps.SessionFor(AppsServer.Her, host));

        reported.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var error = metrics.Published.OfType<ErrorEvent>().ShouldHaveSingleItem();
        error.TenantId.ShouldBe(AppsServer.Her.TenantId);
        error.Service.ShouldBe("mcp-apps");
        error.ErrorType.ShouldBe(AppErrors.ErrorType);
        error.Message.ShouldContain($"glucose-{id}-preview");
        error.Message.ShouldContain("TypeError: rows is undefined");
        error.Message.ShouldNotContain("draw@/main.js");
    }

    // A check's page reports through its own session too, and is answered as kept, but nothing is: the
    // check's report already shows the agent those page errors, a check is a new page per viewport and run,
    // so keeping them would push people's reports out of the newest Errors:Kept, and nobody met them, so
    // the operator is not told. Nor does a check spend its session's minute.
    [Fact]
    public async Task AChecksReport_IsAnsweredButKeptNowhere_AndNeverReachesTheOperator()
    {
        var metrics = new Tests.Unit.RecordingMetricsPublisher();
        await using var apps = await AppsServer.StartAsync(
            s => s with { Errors = s.Errors with { PerSessionPerMinute = 1 } },
            services => services.AddSingleton<IMetricsPublisher>(metrics));
        var id = AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "glucose"));
        var host = apps.Preview("glucose", id);
        var check = apps.CheckSessionFor(AppsServer.Her, host, "call-token", apps.Clock.GetUtcNow().AddSeconds(30));

        using var first = await apps.ReportAsync(host, Uncaught, check);
        using var second = await apps.ReportAsync(host,
            """{"kind":"write","message":"no","route":"/","write":{"operation":"run","path":"/ha/light.kitchen/turn_on","envelope":{"errorCode":"permission_denied","message":"no"}}}""",
            check);

        first.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        second.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await apps.GlobAsync(AppsServer.Her, "**/errors")).ShouldBeEmpty();
        metrics.Published.OfType<ErrorEvent>().ShouldBeEmpty();
    }

    // What a browser says is kept as it said it: quotes, markup and accents read back as written, never as
    // \u escapes the agent would have to decode.
    [Fact]
    public async Task AReportsText_IsKeptAsWritten()
    {
        var host = _apps.Published("glucose", _id);
        const string message = "TypeError: Cannot read properties of undefined (reading 'rows') <canvas> + glucemia baja";

        using var reported = await _apps.ReportAsync(host, new JsonObject { ["kind"] = "error", ["message"] = message, ["route"] = "/día" }.ToJsonString(),
            _apps.SessionFor(AppsServer.Her, host));

        reported.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var raw = await _apps.ReadAsync(AppsServer.Her, "/glucose/errors");
        raw.ShouldContain(message);
        raw.ShouldContain("/día");
    }

    // A shared app runs on every member's phone, and its author reads the errors file: a page could throw
    // what it read about its viewer (or post /_errors itself) and so hand it to the author past the reach an
    // owner approved. Another member's report keeps only what the server can check — the kind, a standard
    // error type, the stack's places in the app's own served files, a route that names a served file, a
    // read's operation, approved mount and code — and says it was reduced; no text the page wrote is kept,
    // in the file or in the operator's event. The author's own report keeps its text.
    [Fact]
    public async Task AnotherMembersReport_KeepsOnlyWhatTheServerChecks_AndNoTextThePageWrote()
    {
        var metrics = new Tests.Unit.RecordingMetricsPublisher();
        await using var apps = await AppsServer.StartAsync(services: services => services.AddSingleton<IMetricsPublisher>(metrics));
        var id = AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "glucose"));
        await apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<script type=\"module\" src=\"/main.js\"></script>");
        await apps.CreateAsync(AppsServer.Her, "/glucose/main.js", "throw new TypeError('rows is undefined');");
        await apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        apps.Spaces.Share(AppsServer.Her.TenantId, id, approved: new AppReach { Reads = ["/sugary"] });
        var host = apps.Published("glucose", id);
        var his = apps.SessionFor(AppsServer.Him, host);
        const string canary = "her-lentils-180";
        var bodies = new[]
        {
            new JsonObject
            {
                ["kind"] = "error", ["message"] = $"TypeError: {canary}",
                ["stack"] = $"TypeError: {canary}\n    at {canary} (https://{host}/main.js?{canary}:3:7)\n"
                            + $"    at https://{host}/{canary}.js:1:1\n    at https://cdn.jsdelivr.net/npm/{canary}@1.0.0/x.js:9:9\n"
                            + $"    at https://{host}/_app/apps.js:12:3\n    at https://{host}///main.js//:5:1",
                ["route"] = $"/{canary}"
            },
            new JsonObject { ["kind"] = "rejection", ["message"] = $"{canary}Error: {canary}", ["route"] = "/" },
            new JsonObject
            {
                ["kind"] = "read", ["message"] = canary, ["route"] = "///index.html//",
                ["read"] = new JsonObject
                {
                    ["operation"] = "query", ["path"] = $"/sugary/{canary}",
                    ["envelope"] = new JsonObject { ["errorCode"] = "permission_denied", ["message"] = canary, ["hint"] = canary }
                }
            },
            new JsonObject
            {
                ["kind"] = "read", ["message"] = canary, ["route"] = "/",
                ["read"] = new JsonObject
                {
                    ["operation"] = "read", ["path"] = $"/{canary}/a.md",
                    ["envelope"] = new JsonObject { ["errorCode"] = "permission_denied", ["message"] = canary }
                }
            },
            new JsonObject
            {
                ["kind"] = "ask", ["message"] = $"TypeError: {canary}", ["route"] = "/",
                ["ask"] = new JsonObject
                {
                    ["envelope"] = new JsonObject { ["errorCode"] = "invalid_reply", ["message"] = canary, ["hint"] = canary }
                }
            },
            new JsonObject
            {
                ["kind"] = "write", ["message"] = $"TypeError: {canary}", ["route"] = "/",
                ["write"] = new JsonObject
                {
                    ["operation"] = "move", ["path"] = $"/{canary}/a.md", ["destination"] = $"/sugary/{canary}",
                    ["envelope"] = new JsonObject { ["errorCode"] = "permission_denied", ["message"] = canary, ["hint"] = canary }
                }
            }
        };

        foreach (var body in bodies)
        {
            using var reported = await apps.ReportAsync(host, body.ToJsonString(), his, userAgent: $"Mozilla/5.0 {canary}");
            reported.StatusCode.ShouldBe(HttpStatusCode.NoContent, await reported.Content.ReadAsStringAsync());
        }

        (await apps.ReadAsync(AppsServer.Her, "/glucose/errors")).ShouldNotContain(canary);
        metrics.Published.OfType<ErrorEvent>().ShouldAllBe(e => !e.Message.Contains(canary));
        var entries = (await EntriesAsync(apps)).Reverse().ToList();
        entries.ShouldAllBe(e => e["viewer"]!.GetValue<string>() == AppsServer.Him.UserId
                                 && e["reduced"] != null && e["message"] == null && e["stack"] == null && e["userAgent"] == null);
        entries[0]["name"]!.GetValue<string>().ShouldBe("TypeError");
        // Kept in the server's own spelling: how the page wrote a path (its slashes) is the page's word too.
        entries[0]["frames"]!.AsArray().Select(f => f!.GetValue<string>()).ShouldBe(["/main.js:3:7", "/_app/apps.js:12:3", "/main.js:5:1"]);
        entries[0]["route"].ShouldBeNull();
        entries[1]["kind"]!.GetValue<string>().ShouldBe("rejection");
        entries[1]["name"]!.GetValue<string>().ShouldBe("Error");
        entries[1]["route"]!.GetValue<string>().ShouldBe("/");
        entries[2]["route"]!.GetValue<string>().ShouldBe("/index.html");
        entries[2]["read"]!.ToJsonString().ShouldBe("""{"operation":"query","path":"/sugary","envelope":{"errorCode":"permission_denied","retryable":false}}""");
        entries[3]["read"]!["path"].ShouldBeNull();
        // An ask's report is its code alone: no error type read off the page's words, nothing it asked or got back.
        entries[4]["name"].ShouldBeNull();
        entries[4]["ask"]!.ToJsonString().ShouldBe("""{"envelope":{"errorCode":"invalid_reply","retryable":false}}""");
        metrics.Published.OfType<ErrorEvent>().ElementAt(4).Message.ShouldBe($"glucose-{id}: ask: invalid_reply");
        // A write's report is its operation, its code and only a mount its granted writes name (this approval
        // names none, so neither end's mount is kept, not even one it reads): no error type, no path below.
        entries[5]["name"].ShouldBeNull();
        entries[5]["write"]!.ToJsonString().ShouldBe("""{"operation":"move","envelope":{"errorCode":"permission_denied","retryable":false}}""");
        var written = metrics.Published.OfType<ErrorEvent>().ElementAt(5);
        written.Message.ShouldBe($"glucose-{id}: write: permission_denied");
        written.TenantId.ShouldBe(AppsServer.Him.TenantId);
        written.ErrorType.ShouldBe(AppErrors.ErrorType);
        metrics.Published.OfType<ErrorEvent>().First().Message.ShouldBe($"glucose-{id}: error: TypeError");

        using var hers = await apps.ReportAsync(host, bodies[0].ToJsonString(), apps.SessionFor(AppsServer.Her, host),
            userAgent: $"Mozilla/5.0 {canary}");
        var own = (await EntriesAsync(apps))[0];
        own["reduced"].ShouldBeNull();
        own["message"]!.GetValue<string>().ShouldBe($"TypeError: {canary}");
        own["stack"]!.GetValue<string>().ShouldContain($"/{canary}.js:1:1");
        own["route"]!.GetValue<string>().ShouldBe($"/{canary}");
        metrics.Published.OfType<ErrorEvent>().Last().Message.ShouldContain(canary);
    }

    // A shared app's member reports the writes that failed in their browser: each keeps a mount only where a
    // write pattern the published origin grants names it, and the origin grants what the served manifest asks
    // within an owner's approval. So the mount of an approved pattern is kept, at either end of a move, and the
    // mount of a pattern the manifest asks but no owner approved is cut like one it never named.
    [Fact]
    public async Task AnotherMembersFailedWrite_KeepsTheMountOfAnApprovedPattern_AndCutsOneOnlyTheManifestAsks()
    {
        await using var apps = await AppsServer.StartAsync();
        var id = AppsServer.IdIn(await apps.AppAsync(AppsServer.Her, "glucose"));
        await apps.CreateAsync(AppsServer.Her, "/glucose/app.json",
            """{"name":"Glucose today","accentColor":"#e9601f","description":"My glucose today.","reads":["/sugary"],"writes":["/timers","/notes/lists/**"]}""",
            overwrite: true);
        await apps.CreateAsync(AppsServer.Her, "/glucose/index.html", "<p>Glucose</p>");
        await apps.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        apps.Spaces.Share(AppsServer.Her.TenantId, id, approved: new AppReach { Reads = ["/sugary"], Writes = ["/timers"] });
        var host = apps.Published("glucose", id);
        var his = apps.SessionFor(AppsServer.Him, host);
        static JsonObject failed(string operation, string path, string? destination = null)
        {
            var write = new JsonObject
            {
                ["operation"] = operation, ["path"] = path,
                ["envelope"] = new JsonObject { ["errorCode"] = "transient_dependency", ["message"] = "the voice hub is unreachable" }
            };
            if (destination is not null)
            {
                write["destination"] = destination;
            }

            return new JsonObject { ["kind"] = "write", ["message"] = "ReadError", ["route"] = "/", ["write"] = write };
        }

        foreach (var body in new[]
                 {
                     failed("move", "/timers/pasta", "/notes/lists/pasta"), failed("move", "/notes/lists/rice", "/timers/rice"),
                     failed("create", "/notes/lists/shopping.md")
                 })
        {
            using var reported = await apps.ReportAsync(host, body.ToJsonString(), his);
            reported.StatusCode.ShouldBe(HttpStatusCode.NoContent, await reported.Content.ReadAsStringAsync());
        }

        var writes = (await EntriesAsync(apps)).Reverse().Select(e => e["write"]!.ToJsonString()).ToList();
        writes.ShouldBe(
        [
            """{"operation":"move","path":"/timers","envelope":{"errorCode":"transient_dependency","retryable":true}}""",
            """{"operation":"move","destination":"/timers","envelope":{"errorCode":"transient_dependency","retryable":true}}""",
            """{"operation":"create","envelope":{"errorCode":"transient_dependency","retryable":true}}"""
        ]);
    }

    // The errors as the agent reads them: one JSON object a line, newest first.
    private Task<IReadOnlyList<JsonNode>> EntriesAsync() => EntriesAsync(_apps);

    private static async Task<IReadOnlyList<JsonNode>> EntriesAsync(AppsServer apps, string slug = "glucose")
    {
        var read = await apps.CallAsync("fs_read", new Dictionary<string, object?> { ["path"] = $"/{slug}/errors" },
            AppsServer.TurnOf(AppsServer.Her));
        var content = read["content"]?.GetValue<string>() ?? throw new InvalidOperationException(read.ToJsonString());
        return
        [
            .. content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonNode.Parse(line[(line.IndexOf(": ", StringComparison.Ordinal) + 2)..])!)
        ];
    }
}
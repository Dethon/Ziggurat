using System.Net;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Sugary;
using McpServerApps.Settings;
using McpServerSugary.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.AppsRunner;

// A built app's background script: with every page closed it runs on its interval in the real runner, as
// each person who turned the app's notifications on, reads the household as them and tells them alone.
// Against the agent's real route over Sugary, whose log is each person's own, so who a script reads as
// shows. The clock is the test's, shared by the apps server and the agent; a relay in front of the runner
// keeps what is sent to it.
[Collection(AppsRunnerCollection.Name)]
public class AppsBackgroundTests(AppsRunnerContainer container) : AppsNotificationsDriver, IAsyncLifetime
{
    private const int EveryMinutes = 5;
    private static readonly TimeSpan _poll = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _interval = TimeSpan.FromMinutes(EveryMinutes);

    // Tells its viewer what their own log says.
    private const string TellsNotes =
        """
        const { rows } = await apps.query('/sugary', 'select notes from meals');
        await apps.notify({ title: 'Notes', body: rows.map((row) => row[0]).join(', ') });
        """;

    private readonly ArmedClock _clock = new();
    private SugaryServer _sugary = null!;
    private TextFileServer _notes = null!;
    private AppCallsAgent _agent = null!;
    private RecordingRunner _runner = null!;

    public async Task InitializeAsync()
    {
        _sugary = await SugaryServer.StartAsync(sugaryPeople: new HouseholdSugaryPeople(
        [
            new SugaryPerson(AppsServer.Her.UserId, "Her", ReadsEveryLog: false),
            new SugaryPerson(AppsServer.Him.UserId, "Him", ReadsEveryLog: false)
        ]));
        await SaveMealAsync(AppsServer.Her, "her lentils");
        await SaveMealAsync(AppsServer.Him, "his paella");
        _notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["kept.md"] = "as it was" });
        var households = new AgentHouseholds();
        households.Add(AppsServer.Her.TenantId, new AgentDefinition
        {
            Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [_sugary.Endpoint, _notes.Endpoint],
            EnabledFeatures = ["filesystem"],
            WhitelistPatterns = ["domain__filesystem__*"]
        });
        _agent = await AppCallsAgent.StartAsync(households, new SharedServers { Sugary = _sugary.Endpoint }, clock: _clock);
        _runner = await RecordingRunner.StartAsync(container.Address);
    }

    public async Task DisposeAsync()
    {
        await _runner.DisposeAsync();
        await _agent.DisposeAsync();
        await _notes.DisposeAsync();
        await _sugary.DisposeAsync();
    }

    [Fact]
    public async Task WithEveryPageClosed_AScriptTellsEachPersonWhatItReadAsThem_AndRunsForNobodyElse()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);
        _runner.Runs.ShouldBe(1, "he never turned them on");
        Told().ShouldBe([("her-phone", "her lentils")]);

        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");
        await PassAsync(_interval);

        _runner.Runs.ShouldBe(3);
        Told().Skip(1).ShouldBe([("her-phone", "her lentils"), ("his-phone", "his paella")], ignoreOrder: true);
    }

    // What runs is what is served: the tree, the preview among it, changes nothing until a publish, which
    // needs nobody to agree again, and a rollback brings back the script it served.
    [Fact]
    public async Task TheServedCommitsScriptRuns_AndAPublishOrARollbackChangesTheNext()
    {
        await using var server = await RunningAsync("await apps.notify({ title: 'Which', body: 'first' });");
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await PassAsync(_interval);

        await WriteAsync(server, "await apps.notify({ title: 'Which', body: 'second' });");
        await PassAsync(_interval);
        await ShouldRunAsync(server, "./publish");
        await PassAsync(_interval);
        await ShouldRunAsync(server, "./rollback HEAD~1");
        await PassAsync(_interval);

        Told().Select(told => told.Body).ShouldBe(["first", "first", "second", "first"]);
    }

    // A script published later runs for whoever had notifications on before there was one.
    [Fact]
    public async Task AScriptPublishedLater_RunsForWhoeverHadThemOn()
    {
        await using var server = await RunningAsync(script: null);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await PassAsync(_interval);
        _runner.Runs.ShouldBe(0);

        await WriteAsync(server, TellsNotes, withManifest: true);
        await PassAsync(_interval);
        _runner.Runs.ShouldBe(0);
        await ShouldRunAsync(server, "./publish");
        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "her lentils")]);
    }

    // Shared, the script reads no more than an owner approved, its author's run too, and once approved it does.
    [Fact]
    public async Task ASharedAppsScript_ReadsOnlyWithinTheApprovedReach()
    {
        await using var server = await RunningAsync(
            """
            try {
              await apps.query('/sugary', 'select notes from meals');
              await apps.notify({ title: 'Read', body: 'went through' });
            } catch (error) {
              await apps.notify({ title: 'Refused', body: [error instanceof apps.ReadError, error.name, error.operation, error.path,
                error.errorCode, error.retryable, error.message.length > 0, error.hint?.length > 0].join(' ') });
            }
            """);
        var host = Share(server, AppReach.None);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");

        await PassAsync(_interval);
        Told().Select(told => told.Body).ShouldBe(Enumerable.Repeat("true ReadError query /sugary permission_denied false true true", 2));
        Share(server);
        await PassAsync(_interval);

        Told().Skip(2).Select(told => told.Body).ShouldBe(["went through", "went through"]);
    }

    // Any of a person's sessions that stands will do, and one that ended takes its own device with it; with
    // none left nothing runs, nor comes back with them.
    [Fact]
    public async Task ARun_StandsOnAnySessionThatStillDoes_AndEndsWithTheLast()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host, "session-phone"), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host, "session-laptop"), "her-laptop");
        SignIns.End("session-phone");

        await PassAsync(_interval);
        Told().ShouldBe([("her-laptop", "her lentils")]);

        SignIns.End("session-laptop");
        await PassAsync(_interval);
        SignIns.Restore("session-phone");
        SignIns.Restore("session-laptop");
        await PassAsync(_interval);

        _runner.Runs.ShouldBe(1);
        (await StatusAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-laptop")).ShouldBe((true, false));
    }

    public enum ForNow
    {
        Suspended,
        AccountsDown,
        FeatureOff,
        FeatureUnreadable,
        SpacesUnreadable,
        SpacesRefused
    }

    // What only cannot be said now runs nothing, for the author as for anybody, and everything is as it was
    // afterwards.
    [Theory]
    [InlineData(ForNow.Suspended)]
    [InlineData(ForNow.AccountsDown)]
    [InlineData(ForNow.FeatureOff)]
    [InlineData(ForNow.FeatureUnreadable)]
    [InlineData(ForNow.SpacesUnreadable)]
    [InlineData(ForNow.SpacesRefused)]
    public async Task WhileItCannotBeSaid_NothingRuns_AndNothingIsTurnedOff(ForNow why)
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");

        void set(bool on)
        {
            SignIns.Suspended = on && why == ForNow.Suspended;
            SignIns.Down = on && why == ForNow.AccountsDown;
            server.Feature.On = !(on && why == ForNow.FeatureOff);
            server.Feature.Down = on && why == ForNow.FeatureUnreadable;
            server.Spaces.Down = on && why == ForNow.SpacesUnreadable;
            server.Spaces.Refuses = on && why == ForNow.SpacesRefused;
        }

        set(true);
        await PassAsync(_interval);
        _runner.Runs.ShouldBe(0);

        set(false);
        await PassAsync(_interval);
        Told().ShouldBe([("her-phone", "her lentils"), ("his-phone", "his paella")], ignoreOrder: true);
    }

    [Fact]
    public async Task UnsharedFromSomebody_ItRunsForThemNoMore_AndStillForItsAuthor()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");

        server.Spaces.Unshare(AppsServer.Her.TenantId);
        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "her lentils")]);
        Share(server);
        (await StatusAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone")).ShouldBe((true, false));
    }

    // The script's reads are the page's own: the same arguments, the same answers.
    [Fact]
    public async Task AScriptsReads_AreThePagesOwn()
    {
        await using var server = await RunningAsync(
            """
            const readme = await apps.blob('/sugary/README.md');
            const answers = {
              query: await apps.query('/sugary', 'select notes from meals', { maxRows: 1 }),
              read: await apps.read('/sugary/README.md', { limit: 3 }),
              glob: await apps.glob('/sugary', 'README*'),
              info: await apps.info('/sugary/README.md'),
              blob: [readme instanceof Blob, readme.size, (await readme.text()).length]
            };
            console.log(JSON.stringify(answers));
            await call('keep', answers);
            """);
        var host = Share(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        await PassAsync(_interval);

        // The answers as they went to the script: one for each read, in the order it asked.
        var answered = _runner.SentToRunner.Where(sent => sent.Contains("\"answer\"")).Select(sent => JsonNode.Parse(sent)!).ToList();
        async Task<JsonNode> page(string operation, JsonObject arguments) =>
            JsonNode.Parse(await (await server.ReadAsync(host, operation, arguments, hers)).Content.ReadAsStringAsync())!;
        var blob = await (await server.ReadAsync(host, AppCalls.Operations.Blob, new JsonObject { ["path"] = "/sugary/README.md" }, hers))
            .Content.ReadAsByteArrayAsync();
        answered[0]["value"]!["base64"]!.GetValue<string>().ShouldBe(Convert.ToBase64String(blob));
        JsonNode[] expected =
        [
            await page(AppCalls.Operations.Query, new JsonObject { ["maxRows"] = 1, ["path"] = "/sugary", ["sql"] = "select notes from meals" }),
            await page(AppCalls.Operations.Read, new JsonObject { ["limit"] = 3, ["filePath"] = "/sugary/README.md" }),
            await page(AppCalls.Operations.Glob, new JsonObject { ["basePath"] = "/sugary", ["pattern"] = "README*" }),
            await page(AppCalls.Operations.Info, new JsonObject { ["path"] = "/sugary/README.md" })
        ];
        expected.Select((answer, i) => JsonNode.DeepEquals(answered[i + 1]["value"], answer))
            .ShouldBe(Enumerable.Repeat(true, expected.Length));
        answered[^1]["error"]!["errorCode"]!.GetValue<string>().ShouldBe("permission_denied");
    }

    // The bridge is the runner's connection and its few calls: no write is among them whatever the manifest
    // grants, nothing a script says makes it somebody else, and a call it may not make answers the envelope.
    [Fact]
    public async Task AScriptThatSpeaksForItself_WritesNothing_AndIsNobodyElse()
    {
        await using var server = await RunningAsync(
            """
            const tried = [];
            const attempt = async (name, args) => {
              try { const got = await call(name, args); tried.push(`${name}:${JSON.stringify(got.rows ?? got)}`); }
              catch (error) { tried.push(`${name}:${error.errorCode}`); }
            };
            await attempt('create', { filePath: '/sugary/x.json', content: '{}' });
            await attempt('remove', { path: '/sugary/README.md' });
            await attempt('run', { path: '/sugary/x', args: [] });
            await attempt('enable', { endpoint: 'https://push.example.org/his-phone', p256dh: 'x', auth: 'y' });
            await attempt('nothing', {});
            await attempt('query', 'not an object');
            await attempt('query', { path: '/sugary', sql: 'select notes from meals', person: 'user-him', viewer: 'user-him' });
            await attempt('notify', { title: 'x', userId: 'user-him' });
            await attempt('notify', { title: 'x', path: '//evil.example/' });
            const shown = [typeof apps.create, typeof apps.run, typeof apps.notifications, typeof apps.ask].join(' ');
            for (const [i, line] of tried.entries()) await apps.notify({ title: `${i}`, body: line });
            await apps.notify({ title: 'members', body: shown });
            """, writes: ["/sugary"]);
        var host = Share(server, new AppReach { Reads = ["/sugary"], Writes = ["/sugary"] });
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host, "his-session"), "his-phone");
        SignIns.End("his-session");

        await PassAsync(_interval);

        var hers = Push.Sent.OrderBy(sent => int.TryParse(sent.Payload["title"]!.GetValue<string>(), out var n) ? n : 99)
            .Select(sent => sent.Payload["body"]!.GetValue<string>()).ToList();
        hers.Take(6).ShouldBe([
            "create:permission_denied", "remove:permission_denied", "run:permission_denied", "enable:permission_denied",
            "nothing:permission_denied", "query:invalid_argument"
        ]);
        hers[6].ShouldNotContain("paella");
        hers.Skip(7).Take(2).ShouldBe(["notify:invalid_argument", "notify:invalid_argument"]);
        hers[^1].ShouldBe("undefined undefined undefined undefined");
        Push.Sent.ShouldAllBe(sent => sent.Endpoint == Endpoint("her-phone"));
        (await server.ReadAsync(host, AppCalls.Operations.Info, new JsonObject { ["path"] = "/sugary/README.md" },
            server.SessionFor(AppsServer.Her, host))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // Where the same app's page may write, approved by an owner, its script may not: the files are as they
    // were, and the page's own write shows that they need not have been.
    [Fact]
    public async Task WhereItsPageMayWrite_AScriptStillChangesNothing()
    {
        await using var server = await RunningAsync(
            """
            const tried = [];
            for (const [name, args] of [
              ['create', { filePath: '/notes/new.md', content: 'from the script' }],
              ['edit', { filePath: '/notes/kept.md', edits: [{ oldString: 'as it was', newString: 'changed' }] }],
              ['move', { sourcePath: '/notes/kept.md', destinationPath: '/notes/moved.md' }],
              ['remove', { path: '/notes/kept.md' }]
            ]) {
              try { await call(name, args); tried.push('went through'); } catch (error) { tried.push(error.errorCode); }
            }
            await apps.notify({ title: 'Tried', body: tried.join(' ') });
            """, writes: ["/notes"]);
        var host = Share(server, new AppReach { Reads = ["/sugary"], Writes = ["/notes"] });
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "permission_denied permission_denied permission_denied permission_denied")]);
        Directory.GetFiles(_notes.Directory).Select(Path.GetFileName).ShouldBe(["kept.md"]);
        (await File.ReadAllTextAsync(Path.Combine(_notes.Directory, "kept.md"))).ShouldBe("as it was");
        (await server.ReadAsync(host, AppCalls.Operations.Create,
            new JsonObject { ["filePath"] = "/notes/new.md", ["content"] = "from the page" }, hers)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await File.ReadAllTextAsync(Path.Combine(_notes.Directory, "new.md"))).ShouldBe("from the page");
    }

    // Nothing that opens anything, nor says whose run it is, is ever sent to where the agent's code runs.
    [Fact]
    public async Task NothingThatOpensAnything_OrSaysWhoseRunItIs_ReachesTheRunner()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        var session = server.SessionFor(AppsServer.Her, host, "secret-session");
        await TurnOnAsync(server, host, session, "secret-device");

        await PassAsync(_interval);

        Told().ShouldBe([("secret-device", "her lentils")]);
        var sent = _runner.SentToRunner;
        sent.ShouldContain(message => message.Contains("\"run\""));
        sent.ShouldContain(message => message.Contains("her lentils"), "the read's own answer is what a script is for");
        string[] never =
        [
            "eyJ", "secret", "push.example.org", session, AppsServer.Her.UserId, AppsServer.Her.TenantId, app.Id, host,
            AppsServer.AppsDomain, server.PagesAddress, _agent.Address, _sugary.Endpoint, "Cookie", "Authorization", "Bearer",
            server.Settings.Mcp.SharedSecret, server.Settings.WebPush.PrivateKey!, server.Settings.WebPush.PublicKey!
        ];
        never.Where(secret => sent.Any(message => message.Contains(secret, StringComparison.OrdinalIgnoreCase))).ShouldBeEmpty();
    }

    // However a run goes, the next is due when it would have been.
    [Fact]
    public async Task ARunThatFails_OrCannotStart_LeavesTheNextOneDueOnTime()
    {
        await using var server = await RunningAsync(TellsNotes + "\nthrow new Error('after telling');");
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);
        Told().Count.ShouldBe(1);
        _runner.Down = true;
        await PassAsync(_interval);
        Told().Count.ShouldBe(1);
        _runner.Down = false;
        await PassAsync(_interval);

        Told().Count.ShouldBe(2);
        _runner.Runs.ShouldBe(2);
    }

    // One app's, or one household's, unreadable files are its own trouble: everybody else's scripts run.
    [Fact]
    public async Task WhatCannotBeRead_StopsNobodyElsesRuns()
    {
        await using var server = await RunningAsync(TellsNotes);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await server.CreateAsync(AppsServer.Her, "/attic/app.json",
            """{"name":"Attic","accentColor":"#abc","description":"First by name.","background":{"script":"background.js","everyMinutes":5}}""");
        await server.CreateAsync(AppsServer.Her, "/attic/index.html", "<p>attic</p>");
        await server.CreateAsync(AppsServer.Her, "/attic/background.js", "await apps.notify({ title: 'x' });");
        (await server.ExecAsync(AppsServer.Her, "/attic", "./publish"))["exitCode"]!.GetValue<int>().ShouldBe(0);
        var attic = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single(app => app.Slug == "attic");
        await File.WriteAllTextAsync(server.Store.DevicesFile(attic), "not json");
        var broken = Directory.CreateDirectory(Path.Combine(server.Settings.StoragePath, "a-broken-household", "brokenapp"));
        await File.WriteAllTextAsync(Path.Combine(broken.FullName, "app.meta.json"), "not json");

        await PassAsync(_interval);

        Told().ShouldBe([("her-phone", "her lentils")]);
    }

    // A call this server fails at is refused like any other, so the script goes on rather than waiting out
    // its time, and nothing of how it failed is in the refusal.
    [Fact]
    public async Task ACallThatFailsHere_IsRefused_AndTheRunGoesOn()
    {
        await using var server = await RunningAsync(
            """
            let code = 'none';
            try { await apps.notify({ title: 'x' }); } catch (error) { code = error.errorCode; }
            await call(`after-${code}`, {});
            """, configure: s => s with { Background = s.Background with { Deadline = TimeSpan.FromSeconds(5) } });
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        await File.WriteAllTextAsync(server.Store.NotifiedFile(app), "not json");

        await PassAsync(_interval);

        var answered = _runner.SentToRunner.Where(sent => sent.Contains("\"answer\"")).ToList();
        answered.Count.ShouldBe(2);
        JsonNode.Parse(answered[0])!["error"]!["errorCode"]!.GetValue<string>().ShouldBe("internal_error");
        answered[0].ShouldNotContain("json", Case.Insensitive);
        Push.Sent.ShouldBeEmpty();
    }

    // A script's notifications are its person's day with the app, and it is told when that is spent.
    [Fact]
    public async Task AScriptsNotifications_AreCountedInThePersonsDay()
    {
        await using var server = await RunningAsync(
            """
            const came = [];
            for (let i = 0; i < 3; i++) {
              try { came.push((await apps.notify({ title: `n${i}`, body: came.join(' ') })).devices); }
              catch (error) { came.push(`${error instanceof apps.NotificationError}:${error.errorCode}:${'freesAt' in error.envelope}`); }
            }
            await call('kept', came);
            if (came.join(' ') !== '1 1 true:quota_exceeded:true') throw new Error(came.join(' '));
            """,
            configure: s => s with { Notifications = s.Notifications with { PerViewerPerDay = 2, PerSessionPerMinute = 1 } });
        var host = Share(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");

        await PassAsync(_interval);

        Push.Sent.Select(sent => sent.Payload["title"]!.GetValue<string>()).ShouldBe(["n0", "n1"]);
        await ShouldBeAsync(await SendAsync(server, host, hers), HttpStatusCode.TooManyRequests, "quota_exceeded");
    }

    // An answer past its bound is refused to the script, which can ask for less, and the run goes on.
    [Fact]
    public async Task AnAnswerTooLarge_IsRefused_AndTheRunGoesOn()
    {
        await using var server = await RunningAsync(
            """
            let code = 'none';
            try { await apps.query('/sugary', 'select notes from meals'); } catch (error) { code = error.errorCode; }
            await apps.notify({ title: 'Too large', body: code });
            """, configure: s => s with { Background = s.Background with { MaxAnswerBytes = 20 } });
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);

        Told().Select(told => told.Body).ShouldBe(["invalid_argument"]);
    }

    // Without somewhere to run them, or keys to notify with, no script runs, though people have them on
    // from when there were both; a page's notifications need the keys alone.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutARunner_OrKeys_NoScriptRuns(bool runner, bool keys)
    {
        string host;
        var copy = Path.Combine(Path.GetTempPath(), "apps-tests", Guid.NewGuid().ToString("N"));
        await using (var before = await RunningAsync(TellsNotes))
        {
            host = Share(before);
            (await TurnOnAsync(before, host, before.SessionFor(AppsServer.Her, host), "her-phone")).StatusCode.ShouldBe(HttpStatusCode.OK);
            CopyDirectory(before.Settings.StoragePath, copy);
        }

        await using var server = await StartAsync(
            s => s with
            {
                StoragePath = copy,
                AgentUrl = _agent.Address,
                Background = s.Background with { Runner = runner ? _runner.Address : "", Poll = _poll },
                WebPush = keys ? s.WebPush : new WebPushConfig()
            },
            services: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock)));
        Share(server);
        var hers = server.SessionFor(AppsServer.Her, host);

        for (var step = 0; step < EveryMinutes * 2; step++)
        {
            _clock.Advance(_poll);
            await Eventually.Settle();
        }

        _runner.Runs.ShouldBe(0);
        (await SendAsync(server, host, hers)).IsSuccessStatusCode.ShouldBe(keys);
    }

    // Any interval holds one run of each, wherever in it theirs falls (an app's id, and so its place, is
    // new each time). The loop is at its wait again once everything due at the last one has run, so each
    // step's runs are over before the next: an advance runs the callback that ends the wait it was at
    // before it returns, so one live after that is the next.
    private async Task PassAsync(TimeSpan span)
    {
        for (var passed = TimeSpan.Zero; passed < span; passed += _poll)
        {
            await _clock.WaitForLiveAsync(_poll);
            _clock.Advance(_poll);
        }

        await _clock.WaitForLiveAsync(_poll);
    }

    private IReadOnlyList<(string Device, string Body)> Told() =>
        [.. Push.Sent.Select(sent => (sent.Endpoint[(sent.Endpoint.LastIndexOf('/') + 1)..], sent.Payload["body"]!.GetValue<string>()))];

    private static string Share(AppsServer server, AppReach? approved = null)
    {
        var app = server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None).GetAwaiter().GetResult().Single();
        server.Spaces.Share(AppsServer.Her.TenantId, app.Id, approved: approved ?? new AppReach { Reads = ["/sugary"] });
        return server.Published("freezer", app.Id);
    }

    private static async Task ShouldRunAsync(AppsServer server, string action) =>
        (await server.ExecAsync(AppsServer.Her, "/freezer", action))["exitCode"]!.GetValue<int>().ShouldBe(0);

    private static async Task WriteAsync(
        AppsServer server, string script, bool withManifest = false, IReadOnlyList<string>? writes = null)
    {
        if (withManifest)
        {
            var manifest = new JsonObject
            {
                ["name"] = "Freezer", ["accentColor"] = "#2f7d6d", ["description"] = "The freezer.",
                ["reads"] = new JsonArray("/sugary"),
                ["writes"] = new JsonArray([.. (writes ?? []).Select(w => (JsonNode)w)]),
                ["background"] = new JsonObject { ["script"] = "background.js", ["everyMinutes"] = EveryMinutes }
            };
            await server.CreateAsync(AppsServer.Her, "/freezer/app.json", manifest.ToJsonString(), overwrite: true);
        }

        await server.CreateAsync(AppsServer.Her, "/freezer/background.js", script, overwrite: true);
    }

    private async Task<AppsServer> RunningAsync(
        string? script, Func<AppsSettings, AppsSettings>? configure = null, IReadOnlyList<string>? writes = null)
    {
        var (server, _) = await PublishedAsync(
            s =>
            {
                var running = s with
                {
                    AgentUrl = _agent.Address,
                    Background = s.Background with { Runner = _runner.Address, Poll = _poll }
                };
                return configure?.Invoke(running) ?? running;
            },
            services: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock)));
        if (script is not null)
        {
            await WriteAsync(server, script, withManifest: true, writes);
            await ShouldRunAsync(server, "./publish");
        }

        return server;
    }

    private async Task SaveMealAsync(Account person, string notes)
    {
        await using var db = _sugary.Services.GetRequiredService<SugaryStore>().For(person);
        db.Meals.Add(new Meal
        {
            Id = Guid.NewGuid(),
            EatenAt = DateTimeOffset.Parse("2026-10-11T12:00:00Z"),
            Notes = notes,
            Outcome = MealOutcome.High,
            FirstEstimate = new Interval(30, 40, 55),
            Items = [],
            CarbsLow = 30,
            Carbs = 40,
            CarbsHigh = 55
        });
        await db.SaveChangesAsync();
    }
}
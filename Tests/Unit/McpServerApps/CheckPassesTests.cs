using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs.Channel;
using McpServerApps.Checks;
using McpServerApps.Settings;
using McpServerApps.Store;
using Moq;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// What `./check --failed` leaves out: the assertion files that have passed as they are. Whether a file has
// is kept per viewport, for the source it ran as, at the route and from the settings it ran with. And what a
// publish says of them: how each came out on the code it serves, or that it never ran on it.
public sealed class CheckPassesTests : IDisposable
{
    private static readonly CheckViewport _phone = new(390, 844);
    private static readonly CheckViewport _desktop = new(1280, 800);
    private static readonly CheckAssertion _one = new("checks/one.js", "return 'one';");
    private static readonly CheckAssertion _two = new("checks/two.js", "return 'two';");

    private readonly BuiltAppStore _store;
    private readonly CheckPasses _passes;
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "check-passes-tests", Guid.NewGuid().ToString("N"));

    public CheckPassesTests()
    {
        _store = new BuiltAppStore(new AppsSettings { AppsDomain = "apps.test", StoragePath = _storage }, TimeProvider.System);
        _passes = new CheckPasses();
    }

    public void Dispose()
    {
        if (Directory.Exists(_storage))
        {
            Directory.Delete(_storage, recursive: true);
        }
    }

    [Fact]
    public async Task AFileNeverRun_HasNotPassed_AndOneThatPassedAtEveryViewportAskedHas()
    {
        var app = await AppAsync();
        var both = Request([_phone, _desktop], _one, _two);

        var before = await NotPassedAsync(app, both);
        await RanAsync(app, both, (_phone, _one, true), (_desktop, _one, true), (_phone, _two, true));

        before.ShouldBe([_one.File, _two.File]);
        (await NotPassedAsync(app, both)).ShouldBe([_two.File]);
        (await NotPassedAsync(app, Request([_phone], _one, _two))).ShouldBeEmpty();
    }

    // A fix that breaks what passed: the file has no longer passed where it now fails, and still has elsewhere.
    [Fact]
    public async Task AFileThatFailsWhereItHadPassed_HasNotPassedThere_AndStillHasAtTheOtherViewport()
    {
        var app = await AppAsync();
        var both = Request([_phone, _desktop], _one);
        await RanAsync(app, both, (_phone, _one, true), (_desktop, _one, true));

        await RanAsync(app, Request([_phone], _one), (_phone, _one, false));

        (await NotPassedAsync(app, both)).ShouldBe([_one.File]);
        (await NotPassedAsync(app, Request([_desktop], _one))).ShouldBeEmpty();
    }

    // A check its deadline cut reports only the files it ran: the others keep what they had passed, so the
    // next --failed runs what is left and no more.
    [Fact]
    public async Task AFileACheckNeverReached_KeepsWhatItHadPassed()
    {
        var app = await AppAsync();
        var both = Request([_phone], _one, _two);
        await RanAsync(app, both, (_phone, _one, true), (_phone, _two, true));

        await RanAsync(app, both, (_phone, _one, true));

        (await NotPassedAsync(app, both)).ShouldBeEmpty();
    }

    // Another source, another route or other settings is another run: what passed as it was has not as it is.
    [Fact]
    public async Task AFileEdited_AnotherRoute_OrOtherSettings_HaveNotPassed()
    {
        var app = await AppAsync();
        var asked = Request([_phone], _one);
        await RanAsync(app, asked, (_phone, _one, true));

        var edited = await NotPassedAsync(app, Request([_phone], _one with { Source = "return 'one, edited';" }));
        var elsewhere = await NotPassedAsync(app, asked with { Path = "/today" });
        var otherwise = await NotPassedAsync(app, asked with { Settings = """{"level":180}""" });

        edited.ShouldBe([_one.File]);
        elsewhere.ShouldBe([_one.File]);
        otherwise.ShouldBe([_one.File]);
        (await NotPassedAsync(app, asked)).ShouldBeEmpty();
    }

    // Checks of one app may end together (Checks:PerHousehold), each rewriting the one file.
    [Fact]
    public async Task ChecksEndingTogether_EachKeepWhatTheyPassed()
    {
        var app = await AppAsync();
        var files = Enumerable.Range(0, 20).Select(n => new CheckAssertion($"checks/{n:00}.js", $"return {n};")).ToArray();

        await Task.WhenAll(files.Select(file => Task.Run(() => RanAsync(app, Request([_phone], file), (_phone, file, true)))));

        (await NotPassedAsync(app, Request([_phone], files))).ShouldBeEmpty();
    }

    [Fact]
    public async Task OnTheCodeTheyRanOn_FilesHavePassedOrFailed_AtWhicheverViewportsTheyRan()
    {
        var app = await AppAsync();
        var code = Code(("app.js", "1"));
        await RanAsync(app, Request([_phone, _desktop], _one, _two), code,
            (_phone, _one, true), (_phone, _two, true), (_desktop, _two, false));

        var standing = await StandingAsync(app, code, _one, _two);

        standing.Passed.ShouldBe([_one.File]);
        standing.Failed.ShouldBe([_two.File]);
        standing.Stale.ShouldBeEmpty();
        standing.NeverRun.ShouldBeEmpty();
    }

    // Kept per file: --only, --failed and a check its deadline cut each say a part, as long as the code is one.
    [Fact]
    public async Task ChecksOfAPartEach_AddUpOnTheSameCode()
    {
        var app = await AppAsync();
        var code = Code(("app.js", "1"));
        await RanAsync(app, Request([_phone], _one), code, (_phone, _one, true));
        await RanAsync(app, Request([_phone], _two) with { Path = "/today" }, code, (_phone, _two, true));

        (await StandingAsync(app, code, _one, _two)).Passed.ShouldBe([_one.File, _two.File]);
    }

    [Fact]
    public async Task AfterAnEditOfTheApp_WhatRanBeforeIsStale_AndSaysWhichFilesChangedSince()
    {
        var app = await AppAsync();
        await RanAsync(app, Request([_phone], _one, _two), Code(("app.js", "1"), ("old.js", "1"), ("same.js", "1")),
            (_phone, _one, true), (_phone, _two, false));

        var standing = await StandingAsync(app, Code(("app.js", "2"), ("new.js", "1"), ("same.js", "1")), _one, _two);

        standing.Passed.ShouldBeEmpty();
        standing.Failed.ShouldBeEmpty();
        standing.Stale.ShouldBe([_one.File, _two.File]);
        standing.ChangedSince.ShouldBe(["app.js", "new.js", "old.js"]);
    }

    // The files are of the newest run that is stale: an older one's would be of a change most of them saw.
    [Fact]
    public async Task FilesThatRanOnDifferentCode_AreStaleSinceTheNewestOfIt()
    {
        var app = await AppAsync();
        await RanAsync(app, Request([_phone], _one), Code(("app.js", "1"), ("style.css", "1")), (_phone, _one, true));
        await RanAsync(app, Request([_phone], _two), Code(("app.js", "2"), ("style.css", "1")), (_phone, _two, true));

        var standing = await StandingAsync(app, Code(("app.js", "2"), ("style.css", "2")), _one, _two);

        standing.Stale.ShouldBe([_one.File, _two.File]);
        standing.ChangedSince.ShouldBe(["style.css"]);
    }

    // One file run again after the fix, the rest not: what they are stale since is still said.
    [Fact]
    public async Task FilesNotRunAgainAfterAFix_AreStale_BesideTheOneThatWas()
    {
        var app = await AppAsync();
        await RanAsync(app, Request([_phone], _one, _two), Code(("app.js", "1")), (_phone, _one, true), (_phone, _two, false));
        var fixedCode = Code(("app.js", "2"));
        await RanAsync(app, Request([_phone], _two), fixedCode, (_phone, _two, true));

        var standing = await StandingAsync(app, fixedCode, _one, _two);

        standing.Passed.ShouldBe([_two.File]);
        standing.Stale.ShouldBe([_one.File]);
        standing.ChangedSince.ShouldBe(["app.js"]);
    }

    [Fact]
    public async Task AFileNeverRun_EditedSince_OrFromOtherSettings_HasNeverRunAsItIs()
    {
        var app = await AppAsync();
        var code = Code(("app.js", "1"));
        await RanAsync(app, Request([_phone], _one), code, (_phone, _one, true));

        (await StandingAsync(app, code, _one, _two)).NeverRun.ShouldBe([_two.File]);
        (await StandingAsync(app, code, _one with { Source = "return 'one, edited';" })).NeverRun.ShouldBe([_one.File]);
        (await _passes.StandingAsync(_store.Shared(app), [_one], """{"level":180}""", code, CancellationToken.None)).NeverRun.ShouldBe([_one.File]);
    }

    // A check the app was edited under says nothing of either version, and --failed goes by the file as it did.
    [Fact]
    public async Task ARunTheAppWasEditedUnder_IsStale_AndStillPassedForTheNextOfTheFailed()
    {
        var app = await AppAsync();
        await RanAsync(app, Request([_phone], _one), null, (_phone, _one, true));

        var standing = await StandingAsync(app, Code(("app.js", "1")), _one);

        standing.Stale.ShouldBe([_one.File]);
        standing.ChangedSince.ShouldBeEmpty();
        (await NotPassedAsync(app, Request([_phone], _one))).ShouldBeEmpty();
    }

    // A day of edits, each checked: the lists of files are kept for the newest few alone.
    [Fact]
    public async Task ManyVersionsChecked_KeepTheFilesOfTheNewestFew()
    {
        var app = await AppAsync();
        var many = Enumerable.Range(0, 200).Select(n => ($"modules/{n:000}.js", "1")).ToArray();
        foreach (var version in Enumerable.Range(0, 30))
        {
            var file = new CheckAssertion($"checks/{version:00}.js", "return 1;");
            await RanAsync(app, Request([_phone], file), Code([("app.js", $"{version}"), .. many]), (_phone, file, true));
        }

        new FileInfo(_store.Shared(app).PassesFile).Length.ShouldBeLessThan(200_000);
        (await StandingAsync(app, Code([("app.js", "30"), .. many]), new CheckAssertion("checks/00.js", "return 1;"))).Stale
            .ShouldBe(["checks/00.js"]);
    }

    private Task<CheckStanding> StandingAsync(BuiltApp app, AppCode code, params CheckAssertion[] assertions) =>
        _passes.StandingAsync(_store.Shared(app), assertions, null, code, CancellationToken.None);

    private static AppCode Code(params (string Path, string Content)[] files) =>
        AppCode.Of(files.ToDictionary(file => file.Path, file => file.Content));

    private Task RanAsync(BuiltApp app, CheckRequest request, params (CheckViewport Viewport, CheckAssertion Assertion, bool Passed)[] outcomes) =>
        RanAsync(app, request, Code(("app.js", "1")), outcomes);

    private async Task<IReadOnlyList<string>> NotPassedAsync(BuiltApp app, CheckRequest request) =>
        [.. (await _passes.NotPassedAsync(_store.Shared(app), request, CancellationToken.None)).Select(assertion => assertion.File)];

    private Task RanAsync(
        BuiltApp app, CheckRequest request, AppCode? code, params (CheckViewport Viewport, CheckAssertion Assertion, bool Passed)[] outcomes) =>
        _passes.RecordAsync(_store.Shared(app), request, new CheckReport
        {
            App = app.Slug,
            Origin = "https://glucose-abc123-preview.apps.test",
            Path = request.Path,
            AskedAt = DateTimeOffset.UnixEpoch,
            StartedAt = DateTimeOffset.UnixEpoch,
            FinishedAt = DateTimeOffset.UnixEpoch,
            Deadline = TimeSpan.FromMinutes(5),
            DeadlineHit = false,
            Viewports =
            [
                .. outcomes.GroupBy(outcome => outcome.Viewport).Select(viewport => new ViewportReport
                {
                    Name = viewport.Key.Name,
                    Width = viewport.Key.Width,
                    Height = viewport.Key.Height,
                    Settled = true,
                    Console = [],
                    FailedRequests = [],
                    PolicyViolations = [],
                    RefusedReads = [],
                    FailedAsks = [],
                    Writes = [],
                    AskWrites = [],
                    Notifications = [],
                    Assertions = [.. viewport.Select(outcome => new AssertionOutcome(outcome.Assertion.File, outcome.Passed, ""))]
                })
            ]
        }, code, CancellationToken.None);

    private static CheckRequest Request(IReadOnlyList<CheckViewport> viewports, params CheckAssertion[] assertions) =>
        new(viewports, "/", Manifest(), assertions, "call-token", Mock.Of<ICallHousehold>());

    private static AppManifest Manifest() =>
        AppManifest.Parse("""{"name":"Glucose","shortName":"Glucose","accentColor":"#2f7d6d","description":"Glucose."}""")
            .ShouldBeOfType<AppManifestParse.Valid>().Manifest;

    private async Task<BuiltApp> AppAsync()
    {
        var app = new BuiltApp
        {
            Id = BuiltAppId.Mint(),
            Slug = "glucose",
            HouseholdId = "household-home",
            Author = new Account("household-home", "user-her"),
            BuildingAgent = "jonas",
            CreatedAt = DateTimeOffset.UnixEpoch
        };
        Directory.CreateDirectory(Path.GetDirectoryName(_store.Shared(app).PassesFile)!);
        await _store.SaveAsync(app, CancellationToken.None);
        return app;
    }
}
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
// is kept per viewport, for the source it ran as, at the route and from the settings it ran with.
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
        _passes = new CheckPasses(_store);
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

    private async Task<IReadOnlyList<string>> NotPassedAsync(BuiltApp app, CheckRequest request) =>
        [.. (await _passes.NotPassedAsync(app, request, CancellationToken.None)).Select(assertion => assertion.File)];

    private Task RanAsync(BuiltApp app, CheckRequest request, params (CheckViewport Viewport, CheckAssertion Assertion, bool Passed)[] outcomes) =>
        _passes.RecordAsync(app, request, new CheckReport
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
        }, CancellationToken.None);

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
        Directory.CreateDirectory(Path.GetDirectoryName(_store.PassesFile(app))!);
        await _store.SaveAsync(app, CancellationToken.None);
        return app;
    }
}
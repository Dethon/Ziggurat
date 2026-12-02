using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Sugary;
using Domain.Tools;
using Domain.Tools.Sugary.Vfs;
using McpServerSugary.Tables;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Sugary;

// Over MCP the writing tools simply do not exist on this server. An agent's own filesystem tools
// still route a write at /sugary to the backend, and what it answers there is this refusal.
public class SugaryFileSystemTests
{
    private readonly SugaryFileSystem _mount = new(Mock.Of<ISugaryLog>(), TimeZoneInfo.Utc, Mock.Of<ITableEngine>(), new ReadSnapshots(TimeProvider.System));

    public static TheoryData<string> Writes => new() { "create", "move", "delete", "create a dose", "delete a dose", "create exercise" };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task AWrite_IsRefusedNamingWhatTheMountCanDo(string write)
    {
        var error = write switch
        {
            "create" => Error(await _mount.CreateAsync("/meals/2026-10.parquet", "x", true, true, CancellationToken.None)),
            "move" => Error(await _mount.MoveAsync("/foods.parquet", "/old.parquet", CancellationToken.None)),
            "create a dose" => Error(await _mount.CreateAsync("/doses/2026-10.parquet", "x", true, true, CancellationToken.None)),
            "delete a dose" => Error(await _mount.DeleteAsync("/doses/2026-10.parquet", CancellationToken.None)),
            "create exercise" => Error(await _mount.CreateAsync("/exercise/2026-10.parquet", "x", true, true, CancellationToken.None)),
            _ => Error(await _mount.DeleteAsync("/meals/2026-10.parquet", CancellationToken.None))
        };

        error.ErrorCode.ShouldBe(ToolError.Codes.UnsupportedOperation);
        error.Hint.ShouldNotBeNull();
        error.Hint.ShouldContain("read");
        error.Hint.ShouldContain("glob");
        error.Hint.ShouldContain("query");
        error.Hint.ShouldNotContain("create");
    }

    // A month has a doses file when a dose was taken in it, whether or not a meal was, and a meal
    // month without doses has none.
    // Served per session, before any call names a household, so it names no zone: her times are read
    // in her household's, which the README she is told to read first names.
    [Fact]
    public void TheMountsDescription_NamesNoZone_AndSendsHerToTheReadmeForIt()
    {
        var description = new SugaryFileSystem(
            Mock.Of<ISugaryLog>(), TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"), Mock.Of<ITableEngine>(), new ReadSnapshots(TimeProvider.System)).DescribeMount;

        description.ShouldNotContain("Europe/Madrid");
        description.ShouldContain("local time");
    }

    [Fact]
    public async Task DoseMonths_AreListedBesideMealMonths()
    {
        var log = new Mock<ISugaryLog>();
        log.Setup(l => l.MealTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DateTimeOffset(2026, 10, 11, 12, 0, 0, TimeSpan.Zero)]);
        log.Setup(l => l.DoseTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DateTimeOffset(2026, 8, 30, 21, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 9, 1, 21, 0, 0, TimeSpan.Zero)]);
        log.Setup(l => l.ExerciseTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        log.Setup(l => l.GlucoseMonthsAsync(It.IsAny<Account>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var mount = new SugaryFileSystem(log.Object, TimeZoneInfo.Utc, Mock.Of<ITableEngine>(), new ReadSnapshots(TimeProvider.System)).For(InMemorySugaryLog.Her);

        var all = (await mount.GlobAsync("/", "**", CancellationToken.None)).ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;
        var doses = (await mount.GlobAsync("/doses", "*.parquet", CancellationToken.None)).ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        all.Entries.ShouldBe([
            "/README.md", "/blood-readings.parquet", "/day-notes.parquet", "/dose-meals.parquet", "/doses/", "/doses/2026-08.parquet", "/doses/2026-09.parquet", "/exercise/",
            "/foods.parquet", "/glucose/", "/heights.parquet", "/items/", "/items/2026-10.parquet", "/meals/", "/meals/2026-10.parquet",
            "/pens.parquet", "/periods.parquet", "/profile.parquet", "/sensors.parquet", "/weights.parquet"
        ]);
        doses.Entries.ShouldBe(["/doses/2026-08.parquet", "/doses/2026-09.parquet"]);
    }

    // Her cycle and who she is are tables at the root, there before she has recorded anything.
    [Fact]
    public async Task HerCycleFiles_AreAtTheRoot()
    {
        var log = new Mock<ISugaryLog>();
        log.Setup(l => l.MealTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        log.Setup(l => l.DoseTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        log.Setup(l => l.ExerciseTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        log.Setup(l => l.GlucoseMonthsAsync(It.IsAny<Account>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var mount = new SugaryFileSystem(log.Object, TimeZoneInfo.Utc, Mock.Of<ITableEngine>(), new ReadSnapshots(TimeProvider.System)).For(InMemorySugaryLog.Her);

        var glob = (await mount.GlobAsync("/", "*.parquet", CancellationToken.None)).ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        glob.Entries.ShouldBe([
            "/blood-readings.parquet", "/day-notes.parquet", "/dose-meals.parquet", "/foods.parquet", "/heights.parquet", "/pens.parquet",
            "/periods.parquet", "/profile.parquet", "/sensors.parquet", "/weights.parquet"
        ]);
    }

    // A month has an exercise file when a session started in it, whatever else she logged then.
    [Fact]
    public async Task ExerciseMonths_AreListedBesideTheOthers()
    {
        var log = new Mock<ISugaryLog>();
        log.Setup(l => l.MealTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        log.Setup(l => l.DoseTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        log.Setup(l => l.GlucoseMonthsAsync(It.IsAny<Account>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        log.Setup(l => l.ExerciseTimesAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DateTimeOffset(2026, 9, 30, 18, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 2, 9, 0, 0, TimeSpan.Zero)]);
        var mount = new SugaryFileSystem(log.Object, TimeZoneInfo.Utc, Mock.Of<ITableEngine>(), new ReadSnapshots(TimeProvider.System)).For(InMemorySugaryLog.Her);

        var exercise = (await mount.GlobAsync("/exercise", "*.parquet", CancellationToken.None))
            .ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value;

        exercise.Entries.ShouldBe(["/exercise/2026-09.parquet", "/exercise/2026-10.parquet"]);
    }

    private static ToolErrorResult Error<T>(FsResult<T> result) where T : class =>
        result.ShouldBeOfType<FsResult<T>.Err>().Error;
}
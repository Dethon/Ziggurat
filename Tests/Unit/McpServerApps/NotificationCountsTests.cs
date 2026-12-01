using Domain.DTOs.Channel;
using McpServerApps.Notifications;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Tests.Unit.McpServerApps;

// One person's day with an app is counted one notification at a time on the app's own directory, so the
// last is taken once however many are sent together, and never made again once the app is deleted.
public sealed class NotificationCountsTests : IDisposable
{
    private static readonly Account _her = new("household-home", "user-her");
    private static readonly Account _him = new("household-home", "user-him");

    private readonly BuiltAppStore _store;
    private readonly NotificationCounts _counts;
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "notification-counts-tests", Guid.NewGuid().ToString("N"));

    public NotificationCountsTests()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        _store = new BuiltAppStore(new AppsSettings { AppsDomain = "apps.test", StoragePath = _storage }, clock);
        _counts = new NotificationCounts(_store, clock);
    }

    public void Dispose()
    {
        if (Directory.Exists(_storage))
        {
            Directory.Delete(_storage, recursive: true);
        }
    }

    [Fact]
    public async Task SendsTogether_TakeTheLastOfEachPersonsDayOnce()
    {
        var app = await _store.CreateAsync(_her.TenantId, _her, "jonas", "freezer", "{}", CancellationToken.None);

        var counted = await Task.WhenAll(Enumerable.Range(0, 60).Select(n => Task.Run(async () =>
            (Person: n % 2 == 0 ? _her : _him,
                Count: await _counts.TryCountAsync(app, n % 2 == 0 ? _her : _him, 5, CancellationToken.None)))));

        foreach (var person in new[] { _her, _him })
        {
            counted.Count(c => c.Person == person && c.Count is NotificationCount.Counted).ShouldBe(5);
            counted.Count(c => c.Person == person && c.Count is NotificationCount.Capped).ShouldBe(25);
        }
    }

    [Fact]
    public async Task ADeletedApp_CountsNothing_AndIsNotMadeAgain()
    {
        var app = await _store.CreateAsync(_her.TenantId, _her, "jonas", "freezer", "{}", CancellationToken.None);
        await _store.DeleteAsync(app);

        (await _counts.TryCountAsync(app, _her, 5, CancellationToken.None)).ShouldBeOfType<NotificationCount.Gone>();

        File.Exists(_store.NotifiedFile(app)).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(_store.NotifiedFile(app))).ShouldBeFalse();
    }

    [Fact]
    public async Task ALimitOfNone_IsNeverFree()
    {
        var app = await _store.CreateAsync(_her.TenantId, _her, "jonas", "freezer", "{}", CancellationToken.None);

        (await _counts.TryCountAsync(app, _her, 0, CancellationToken.None))
            .ShouldBeOfType<NotificationCount.Capped>().FreesAt.ShouldBeNull();
    }
}
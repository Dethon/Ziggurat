using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Voice;
using Infrastructure.Timers;
using McpServerTimers.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Unit.Domain.Alerts;

namespace Tests.Unit.McpServerTimers;

// When a timer rings, and as what. Where an alert comes to be heard is AlertRinger's, and tested there.
public sealed class TimerFireServiceTests : IAsyncLifetime
{
    private const string Home = "0a1b";
    private static readonly Account _nuria = new(Home, "nuria");

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly InMemoryTimerStore _store = new();
    private readonly AlertingVoices _voices = new();
    private readonly AlertingChannels _channels = new();
    private TimerFireService _service = null!;

    public async Task InitializeAsync()
    {
        _service = Service(_voices);
        await _service.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _service.StopAsync(CancellationToken.None);
        _service.Dispose();
    }

    private TimerFireService Service(IHouseholdVoices voices) => new(
        _store, new AlertRinger(voices, _channels, _time, NullLogger<AlertRinger>.Instance), _time, NullLogger<TimerFireService>.Instance);

    private Task ArmAsync(string id, int seconds, string? room, string? text = null)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        return _store.ArmAsync(new ArmedTimer
        {
            Id = id, TenantId = Home, Owner = _nuria, Text = text, AgentId = "jonas",
            Target = room is null ? null : new AnnounceTarget { Room = room },
            DurationSeconds = seconds, CreatedAtUtc = now, FiresAtUtc = now.AddSeconds(seconds)
        });
    }

    [Fact]
    public async Task ADueTimer_RingsAsAnInsistentTimerAlert_Once()
    {
        await ArmAsync("pasta", 5, "Kitchen", "pasta is ready");

        _time.Advance(TimeSpan.FromSeconds(4));
        await Eventually.Settle();
        _voices.Requests.ShouldBeEmpty(); // not due yet

        _time.Advance(TimeSpan.FromSeconds(2));
        await Eventually.Until(() => _voices.Requests.Count == 1, "the timer to ring");

        var (household, request) = _voices.Requests[0];
        household.ShouldBe(Home);
        request.Kind.ShouldBe(AnnounceKind.Timer);
        request.Text.ShouldBe("pasta is ready");
        request.Target.Room.ShouldBe("Kitchen");
        // Kitchen timers ring at full volume from round 1.
        request.Insistent.ShouldBe(new InsistentOptions { GapSeconds = 10, MaxRepeats = 12, RampStartPercent = 100 });
        (await _store.GetAsync(Home, "pasta")).ShouldBeNull(); // fire-once
    }

    // What the person is told, for a timer given no text, is its id and "timer".
    [Fact]
    public async Task ATimerWithNoSatellite_RingsOnItsOwnersChannels()
    {
        await ArmAsync("pasta", 1, room: null);

        _time.Advance(TimeSpan.FromSeconds(2));
        await Eventually.Until(() => _channels.Rung.Count == 1, "the timer to ring");

        var rung = _channels.Rung[0];
        (rung.People.ShouldHaveSingleItem(), rung.Text, rung.Kind, rung.AgentId).ShouldBe((_nuria, "pasta timer", AnnounceKind.Timer, "jonas"));
        _voices.Requests.ShouldBeEmpty();
    }

    // Its voice server failing one ring, however it fails, is that timer's alone: the next still rings.
    [Fact]
    public async Task ARingThatFails_LeavesTheNextTimerItsOwn()
    {
        _voices.Throw = new TaskCanceledException("request timed out");
        await ArmAsync("first", 1, "Kitchen");
        await ArmAsync("second", 3, "Kitchen");

        _time.Advance(TimeSpan.FromSeconds(2));
        await Eventually.Until(() => _voices.Requests.Count == 1, "the first to be tried");
        _time.Advance(TimeSpan.FromSeconds(2));
        await Eventually.Until(() => _voices.Requests.Count == 2, "the second to be tried");

        _voices.Requests[1].Request.Text.ShouldBe("second timer");
    }

    // A ring answers once its words are spoken or given up on, ten seconds later when speech hangs. The
    // next timer is due meanwhile and rings on time.
    [Fact]
    public async Task ARingStillWaitingForItsWords_DoesNotMakeTheNextTimerLate()
    {
        var hanging = new HangingVoices();
        await _service.StopAsync(CancellationToken.None);
        _service = Service(hanging);
        await _service.StartAsync(CancellationToken.None);
        await ArmAsync("first", 1, "Kitchen");
        await ArmAsync("second", 3, "Kitchen");

        _time.Advance(TimeSpan.FromSeconds(2));
        await Eventually.Until(() => hanging.Asked == 1, "the first to ring");
        _time.Advance(TimeSpan.FromSeconds(2));

        await Eventually.Until(() => hanging.Asked == 2, "the second to ring beside it");
    }

    private sealed class HangingVoices : IHouseholdVoices, IInsistentAnnouncer
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public HouseholdVoice For(string tenantId) => new(this, null!, null!);

        public async Task<AnnounceResponse> StartAsync(AnnounceRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _asked);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("never answered");
        }
    }
}
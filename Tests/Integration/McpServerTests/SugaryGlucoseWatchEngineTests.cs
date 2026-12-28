using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Sugary;
using Domain.Exceptions;
using Domain.Security;
using Domain.Security.Sealing;
using Domain.Tools.Sugary.Watches;
using McpServerSugary.Glucose;
using McpServerSugary.Store;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// Her glucose watches judged by the server: after each poll of her link on what it kept and the link's
// state, and on the clock for the sensor's triggers, what was judged kept in her store so a restart
// neither fires again nor forgets, and every fire handed to the watch's effects. The engine, the poller
// and LibreLinkUp's client run on the test's clock; the server's loops are left out, so each poll and
// each pass is the test's.
public class SugaryGlucoseWatchEngineTests
{
    private static readonly string _key = Convert.ToBase64String(SealingKey.Generate().Export());
    private static readonly DateTimeOffset _start = new(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);

    private sealed class RecordingEffects : IGlucoseWatchEffects
    {
        private readonly Lock _gate = new();
        private readonly List<(FiredGlucoseWatch Watch, GlucoseTriggerFire Report)> _fires = [];

        public int Delivered { get; set; } = 1;
        public string? ThrowsFor { get; set; }
        public Func<FiredGlucoseWatch, Task>? During { get; set; }

        public IReadOnlyList<(FiredGlucoseWatch Watch, GlucoseTriggerFire Report)> Fires
        {
            get
            {
                lock (_gate)
                {
                    return [.. _fires];
                }
            }
        }

        public IReadOnlyList<string> FiredIds => [.. Fires.Select(f => f.Watch.Watch.Id)];

        public async Task<GlucoseEffectsOutcome> FireAsync(FiredGlucoseWatch watch, GlucoseTriggerFire report, CancellationToken ct)
        {
            lock (_gate)
            {
                _fires.Add((watch, report));
            }

            if (During is { } during)
            {
                await during(watch);
            }

            return watch.Watch.Id == ThrowsFor
                ? throw new InvalidOperationException("an effect that fails")
                : new GlucoseEffectsOutcome(Delivered);
        }
    }

    private sealed class Harness(FakeLibreLinkUp fake, SugaryServer server, FakeTimeProvider clock, RecordingEffects effects)
        : IAsyncDisposable
    {
        // Her household's settings as the accounts service answers a proof of it; a test changes or fails them.
        public Func<HouseholdSettings> Settings { get; set; } = () => new HouseholdSettings { TimeZone = "Europe/Madrid" };
        public FakeLibreLinkUp Fake => fake;
        public SugaryServer Server => server;
        public FakeTimeProvider Clock => clock;
        public RecordingEffects Effects => effects;
        public DateTimeOffset Now => clock.GetUtcNow();

        public GlucoseWatchEngine Engine { get; private set; } = server.Services.GetRequiredService<GlucoseWatchEngine>();

        // A process started again: nothing of the last one's but what it kept in the store.
        public void Restart() =>
            Engine = ActivatorUtilities.CreateInstance<GlucoseWatchEngine>(server.Services, (TimeProvider)clock);

        public IGlucoseWatches Watches => server.Services.GetRequiredService<IGlucoseWatches>();

        public async Task WatchAsync(
            string id, string triggers, string extra = "", Account? subject = null, bool enabled = true, bool spent = false,
            bool delegated = false, Account? writer = null)
        {
            var spec = GlucoseWatchSpec.Parse(
                $$"""{"name":"{{id}}","triggers":[{{triggers}}],"effects":[{"kind":"prompt","prompt":"Tell her"}]{{extra}}}""");
            var person = subject ?? SugaryServer.Her;
            (await Watches.AddAsync(person, new StoredGlucoseWatch
            {
                Id = id,
                SubjectUserId = person.UserId,
                WriterUserId = (writer ?? person).UserId,
                AgentId = "jonas",
                Spec = spec.ToJson(),
                Enabled = enabled,
                Once = spec.Once,
                Delegation = delegated
                    ? TestDelegations.For(person, ChannelIds.SignalR, new DelegatedObject(DelegatedObject.Watch, id, "{}"))
                    : null,
                CreatedAt = Now,
                Spent = spent
            }, CancellationToken.None)).ShouldBeTrue();
        }

        public async Task PhoneSavedAsync(string zone)
        {
            await using var db = Factory();
            db.PushSubscriptions.Add(new PushSubscription
            {
                UserId = SugaryServer.Her.UserId, TenantId = SugaryServer.Her.TenantId, Endpoint = "https://push.example/her",
                TimeZone = zone
            });
            await db.SaveChangesAsync();
        }

        public async Task KeepAsync(Account person, DateTimeOffset at, double mgPerDl, GlucoseSource source = GlucoseSource.Current)
        {
            await using var db = Factory();
            db.GlucoseReadings.Add(new GlucoseReading
            {
                UserId = person.UserId, TenantId = person.TenantId, At = at, MgPerDl = mgPerDl, Source = source
            });
            await db.SaveChangesAsync();
        }

        // A poll that answered with a reading measured now, kept as the poller keeps one.
        public async Task PollAsync(double mgPerDl, Account? person = null, GlucoseWatchEngine? engine = null)
        {
            var who = person ?? SugaryServer.Her;
            var reading = new SensorReading(Now, mgPerDl, GlucoseTrend.Steady);
            await KeepAsync(who, Now, mgPerDl);
            await (engine ?? Engine).PolledAsync(
                new GlucosePoll(who, [reading], new GlucoseLinkState(_start - TimeSpan.FromDays(1), Now, null, null, null), reading),
                CancellationToken.None);
        }

        public async Task<IReadOnlyList<GlucoseTriggerCondition>> StatesAsync(string id) =>
            await Watches.ConditionsAsync(SugaryServer.Her, id, CancellationToken.None);

        public async Task<GlucoseWatch?> RowAsync(string id)
        {
            await using var db = Factory();
            return await db.GlucoseWatches.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(w => w.TenantId == SugaryServer.Her.TenantId && w.Id == id);
        }

        public SugaryDbContext Factory() =>
            server.Services.GetRequiredService<IDbContextFactory<SugaryDbContext>>().CreateDbContext();

        public async Task LinkAsync(Account person, string email, string password, string patientId)
        {
            var credentials = server.Services.GetRequiredService<GlucoseCredentials>();
            await using (var db = Factory())
            {
                db.GlucoseLinks.Add(new GlucoseLink
                {
                    UserId = person.UserId,
                    TenantId = person.TenantId,
                    Email = email,
                    SealedPassword = credentials.Seal(person, password),
                    Region = "eu",
                    PatientId = patientId,
                    Connections = [new GlucoseConnectionOffered { PatientId = patientId, Name = "Ana García" }],
                    LinkedAt = Now
                });
                await db.SaveChangesAsync();
            }

            await SweepAsync();
        }

        public Task SweepAsync() => server.Services.GetRequiredService<GlucosePoller>().PollDueAsync(CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await server.DisposeAsync();
            await fake.DisposeAsync();
        }
    }

    private static async Task<Harness> StartAsync()
    {
        var clock = new FakeTimeProvider(_start);
        var fake = await FakeLibreLinkUp.StartAsync(clock);
        var effects = new RecordingEffects();
        Harness? harness = null;
        var server = await SugaryServer.StartAsync(
            configure: s => s with { SealingKey = _key },
            services: c =>
            {
                c.Replace(ServiceDescriptor.Singleton(new LibreLinkUpClient(
                    LibreLinkUpClient.CreateHttp(), fake.Regions, clock, NullLogger<LibreLinkUpClient>.Instance)));
                c.Replace(ServiceDescriptor.Singleton(sp => ActivatorUtilities.CreateInstance<GlucosePoller>(sp, (TimeProvider)clock)));
                c.Replace(ServiceDescriptor.Singleton(sp => ActivatorUtilities.CreateInstance<GlucoseWatchEngine>(sp, (TimeProvider)clock)));
                c.Replace(ServiceDescriptor.Singleton<IGlucoseWatchEffects>(effects));
                c.Replace(ServiceDescriptor.Singleton<IHouseholdConfiguration>(
                    new EveryHouseholdIn(TimeZoneInfo.Utc, sugaryOff: () => harness!.Server.SugaryOff.Answer(), settings: _ => harness!.Settings())));
            });
        return harness = new Harness(fake, server, clock, effects);
    }

    [Fact]
    public async Task AFallBelow_FiresItsEffects_OncePerEpisode()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");

        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(65);
        var firedAt = harness.Now;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        var (watch, report) = harness.Effects.Fires.ShouldHaveSingleItem();
        watch.Subject.ShouldBe(SugaryServer.Her);
        watch.Watch.Id.ShouldBe("low");
        watch.Spec.Triggers.ShouldHaveSingleItem().ShouldBe(new GlucoseLevelTrigger(GlucoseBound.Below, 70));
        report.Newest.ShouldNotBeNull().MgPerDl.ShouldBe(65);
        report.At.ShouldBe(firedAt);
        (await harness.RowAsync("low"))!.LastFiredAt.ShouldBe(firedAt);
        (await harness.StatesAsync("low")).ShouldBe([new GlucoseTriggerCondition(0, true, firedAt, true)]);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(80);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(66);
        harness.Effects.Fires.Count.ShouldBe(2);
    }

    // Kept in the store, not the process: a pending `for` survives a restart and fires once.
    [Fact]
    public async Task ARestart_NeitherFiresAgainNorForgetsAPendingFor()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70,"for":{"minutes":10}}""");
        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(65);

        harness.Restart();
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.PollAsync(64);
        harness.Effects.Fires.ShouldBeEmpty();

        harness.Restart();
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.PollAsync(63);
        harness.Effects.Fires.ShouldHaveSingleItem();

        harness.Restart();
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(62);
        harness.Effects.Fires.ShouldHaveSingleItem("the episode fired before the restart");
    }

    // Imported values are history brought in: they make no trend and are no reading of hers now.
    [Fact]
    public async Task ImportedReadings_AreNeitherATrendNorANewestReading()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("falling", """{"trigger":"glucose_trend","falling":1}""");
        await harness.KeepAsync(SugaryServer.Her, harness.Now - TimeSpan.FromMinutes(10), 100);
        await harness.KeepAsync(SugaryServer.Her, harness.Now - TimeSpan.FromMinutes(5), 100);
        await harness.PollAsync(100);
        (await harness.StatesAsync("falling")).ShouldBe([new GlucoseTriggerCondition(0, false, null, false)]);

        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.KeepAsync(SugaryServer.Her, harness.Now - TimeSpan.FromMinutes(14), 300, GlucoseSource.Import);
        await harness.KeepAsync(SugaryServer.Her, harness.Now - TimeSpan.FromMinutes(9), 250, GlucoseSource.ImportHourly);
        await harness.PollAsync(100);

        harness.Effects.Fires.ShouldBeEmpty();
        (await harness.StatesAsync("falling")).ShouldBe([new GlucoseTriggerCondition(0, false, null, false)]);
    }

    // A curve point filling a gap is judged on nothing: only the newest reading is, though the point does
    // inform a rate's fit.
    [Fact]
    public async Task ABackFilledCurvePoint_IsNotJudged()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.PollAsync(100);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.KeepAsync(SugaryServer.Her, harness.Now - TimeSpan.FromMinutes(8), 50, GlucoseSource.Graph);
        await harness.PollAsync(100);

        harness.Effects.Fires.ShouldBeEmpty();
        (await harness.StatesAsync("low")).ShouldBe([new GlucoseTriggerCondition(0, false, null, false)]);
    }

    // Her phone out of reach from one low to the next: only the curve LibreLinkUp gives on its return says that
    // she came out of the first. An import between them says nothing: it may be somebody's edited history.
    [Theory]
    [InlineData(GlucoseSource.Graph, 2)]
    [InlineData(GlucoseSource.Import, 1)]
    public async Task ALow_AfterARecoveryNoPollSaw_FiresAgain_WhereTheCurveShowsIt(GlucoseSource recovery, int fires)
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(65);
        harness.Clock.Advance(TimeSpan.FromHours(3));
        await harness.KeepAsync(SugaryServer.Her, harness.Now - TimeSpan.FromHours(1), 110, recovery);

        await harness.PollAsync(60);

        harness.Effects.Fires.Count.ShouldBe(fires);
    }

    [Fact]
    public async Task NoReadings_CountsHerLastOwnReading_NotAnImportedOne()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("silent", """{"trigger":"sensor","state":"no_readings","for":{"minutes":20}}""");
        var last = harness.Now;
        await harness.PollAsync(100);

        harness.Clock.Advance(TimeSpan.FromMinutes(30));
        await harness.KeepAsync(SugaryServer.Her, harness.Now - TimeSpan.FromMinutes(1), 120, GlucoseSource.Import);
        var poll = new GlucosePoll(SugaryServer.Her, [],
            new GlucoseLinkState(_start - TimeSpan.FromDays(1), harness.Now, null, null, null), new SensorReading(last, 100, GlucoseTrend.Steady));
        await harness.Engine.PolledAsync(poll, CancellationToken.None);

        harness.Effects.Fires.ShouldHaveSingleItem().Report.Since.ShouldBe(last);
    }

    [Fact]
    public async Task DisabledAndSpentWatches_AreNotJudged_AndKeepTheirStates()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("off", """{"trigger":"glucose","below":70}""", enabled: false);
        await harness.WatchAsync("spent", """{"trigger":"glucose","below":70}""", extra: ""","once":true""", spent: true);
        await using (var db = harness.Factory())
        {
            db.GlucoseWatchStates.AddRange(
                new GlucoseWatchState { TenantId = SugaryServer.Her.TenantId, WatchId = "off", TriggerIndex = 0 },
                new GlucoseWatchState { TenantId = SugaryServer.Her.TenantId, WatchId = "spent", TriggerIndex = 0 });
            await db.SaveChangesAsync();
        }

        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);
        await harness.Engine.TickAsync(CancellationToken.None);

        harness.Effects.Fires.ShouldBeEmpty();
        (await harness.StatesAsync("off")).ShouldBe([new GlucoseTriggerCondition(0, false, null, false)]);
        (await harness.StatesAsync("spent")).ShouldBe([new GlucoseTriggerCondition(0, false, null, false)]);
    }

    [Fact]
    public async Task AOnceWatch_IsSpentByAFireThatReachedSomebody()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("once", """{"trigger":"glucose","below":70},{"trigger":"glucose","below":80}""", extra: ""","once":true""");

        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        harness.Effects.Fires.ShouldHaveSingleItem("both triggers fired together, and a one-shot acts once");
        var row = (await harness.RowAsync("once")).ShouldNotBeNull();
        (row.Spent, row.Enabled, row.LastFiredAt).ShouldBe((true, false, harness.Now));
        (await harness.Watches.FindAsync(SugaryServer.Her, "once", CancellationToken.None))!.Enabled.ShouldBeFalse();

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);
        harness.Effects.Fires.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AOnceWatch_WhoseFireReachedNobody_StaysArmed()
    {
        await using var harness = await StartAsync();
        harness.Effects.Delivered = 0;
        await harness.WatchAsync("once", """{"trigger":"glucose","below":70}""", extra: ""","once":true""");

        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);
        var row = (await harness.RowAsync("once")).ShouldNotBeNull();
        (row.Spent, row.Enabled, row.LastFiredAt).ShouldBe((false, true, (DateTimeOffset?)null));

        harness.Effects.Delivered = 1;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(59);
        harness.Effects.Fires.Count.ShouldBe(2, "a fire that reached nobody is tried again while she is still low");
        row = (await harness.RowAsync("once")).ShouldNotBeNull();
        (row.Spent, row.Enabled, row.LastFiredAt).ShouldBe((true, false, harness.Now));
    }

    // The agent away at the crossing (a deploy reconnecting it): the prompt reached nobody, so the
    // episode is not fired, and the next poll that still finds her low fires it. One attempt a poll.
    [Fact]
    public async Task AFireThatReachedNobody_IsTriedAgainAtTheNextPoll_WhileTheConditionHolds()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.PollAsync(100);

        harness.Effects.Delivered = 0;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(65);
        var crossedAt = harness.Now;
        harness.Effects.Fires.Count.ShouldBe(1);
        (await harness.StatesAsync("low")).ShouldBe([new GlucoseTriggerCondition(0, true, crossedAt, false)]);
        (await harness.RowAsync("low"))!.LastFiredAt.ShouldBeNull("nothing reached anybody");

        // The clock's pass judges no reading trigger, so it tries nothing: the next attempt is the next poll.
        await harness.Engine.TickAsync(CancellationToken.None);
        harness.Effects.Fires.Count.ShouldBe(1);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(63);
        harness.Effects.Fires.Count.ShouldBe(2, "still unheard, tried once more on this poll");

        harness.Effects.Delivered = 1;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(62);
        var deliveredAt = harness.Now;
        harness.Effects.Fires.Count.ShouldBe(3);
        harness.Effects.Fires[^1].Report.Since.ShouldBe(crossedAt, "the episode is the one that began at the crossing");
        (await harness.StatesAsync("low")).ShouldBe([new GlucoseTriggerCondition(0, true, crossedAt, true)]);
        (await harness.RowAsync("low"))!.LastFiredAt.ShouldBe(deliveredAt);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(61);
        harness.Effects.Fires.Count.ShouldBe(3, "delivered, the episode is fired");
    }

    // A crossing nobody heard whose low ended before the next poll is not told late.
    [Fact]
    public async Task AFireThatReachedNobody_WhoseConditionLeftBeforeTheRetry_IsNotFiredLate()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.PollAsync(100);

        harness.Effects.Delivered = 0;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(65);
        harness.Effects.Delivered = 1;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(90);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(95);

        harness.Effects.Fires.Count.ShouldBe(1);
        (await harness.StatesAsync("low")).ShouldBe([new GlucoseTriggerCondition(0, false, null, false)]);
        (await harness.RowAsync("low"))!.LastFiredAt.ShouldBeNull();
    }

    // A sensor trigger is judged on the clock too, so its fire nobody heard is tried again on the next pass.
    [Fact]
    public async Task ASensorFireThatReachedNobody_IsTriedAgainOnTheNextClockPass()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("failing", """{"trigger":"sensor","state":"link_failing","for":{"minutes":5}}""");
        await using (var db = harness.Factory())
        {
            db.GlucoseLinks.Add(new GlucoseLink
            {
                UserId = SugaryServer.Her.UserId, TenantId = SugaryServer.Her.TenantId, PatientId = "p", LinkedAt = _start - TimeSpan.FromDays(1),
                LastSuccessAt = _start - TimeSpan.FromMinutes(1), LastFailure = GlucoseLinkFailure.Unreachable, FailingSince = _start
            });
            await db.SaveChangesAsync();
        }

        await harness.Engine.TickAsync(CancellationToken.None);
        harness.Effects.Delivered = 0;
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.Engine.TickAsync(CancellationToken.None);
        harness.Effects.Delivered = 1;
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Engine.TickAsync(CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Engine.TickAsync(CancellationToken.None);

        harness.Effects.Fires.Count.ShouldBe(2);
        harness.Effects.Fires.ShouldAllBe(f => f.Report.Since == _start);
    }

    // A throwing effect delivered nothing: contained, the other watches still fire, and it is tried again.
    [Fact]
    public async Task FailingEffects_AreContained_AndTriedAgainAtTheNextPoll()
    {
        await using var harness = await StartAsync();
        harness.Effects.ThrowsFor = "a";
        await harness.WatchAsync("a", """{"trigger":"glucose","below":70}""");
        await harness.WatchAsync("b", """{"trigger":"glucose","below":70}""");

        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        harness.Effects.FiredIds.ShouldBe(["a", "b", "a"]);
        (await harness.StatesAsync("a")).ShouldHaveSingleItem().FiredThisEpisode.ShouldBeFalse();
        (await harness.StatesAsync("b")).ShouldHaveSingleItem().FiredThisEpisode.ShouldBeTrue();
    }

    // A watch rewritten or removed while its fire was out is not given what was judged of the old one.
    [Theory]
    [InlineData("rewritten")]
    [InlineData("rewritten the same")]
    [InlineData("removed")]
    public async Task AWatchChangedWhileItFires_IsNotGivenTheOldJudgement(string change)
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.WatchAsync("other", """{"trigger":"glucose","below":70}""");
        await harness.PollAsync(100);
        harness.Effects.During = async watch =>
        {
            if (watch.Watch.Id != "low")
            {
                return;
            }

            var spec = change == "rewritten"
                ? GlucoseWatchSpec.Parse("""{"name":"high","triggers":[{"trigger":"glucose","above":250}],"effects":[{"kind":"prompt","prompt":"x"}]}""").ToJson()
                : watch.Watch.Spec;
            if (change == "removed")
            {
                await harness.Watches.RemoveAsync(SugaryServer.Her, "low", CancellationToken.None);
            }
            else
            {
                await harness.Watches.ReplaceAsync(SugaryServer.Her, watch.Watch with { Spec = spec }, CancellationToken.None);
            }
        };

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        harness.Effects.FiredIds.ShouldBe(["low", "other"]);
        (await harness.StatesAsync("low")).ShouldBeEmpty();
        (await harness.RowAsync("low"))?.LastFiredAt.ShouldBeNull();
        (await harness.StatesAsync("other")).ShouldHaveSingleItem().FiredThisEpisode.ShouldBeTrue();
    }

    // A poll and the clock's pass judging her at once fire an episode once.
    [Fact]
    public async Task TwoJudgementsAtOnce_FireOnce()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("silent", """{"trigger":"sensor","state":"link_failing","for":{"minutes":5}}""");
        await using (var db = harness.Factory())
        {
            db.GlucoseLinks.Add(new GlucoseLink
            {
                UserId = SugaryServer.Her.UserId, TenantId = SugaryServer.Her.TenantId, PatientId = "p", LinkedAt = _start,
                LastFailure = GlucoseLinkFailure.CredentialsRefused, FailingSince = _start
            });
            await db.SaveChangesAsync();
        }

        await harness.Engine.TickAsync(CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        var release = new TaskCompletionSource();
        harness.Effects.During = _ => release.Task;

        var first = harness.Engine.TickAsync(CancellationToken.None);
        await Eventually.Until(() => harness.Effects.Fires.Count == 1, "the first judgement fired");
        var second = harness.Engine.TickAsync(CancellationToken.None);
        await Eventually.Settle();
        release.SetResult();
        await Task.WhenAll(first, second);

        harness.Effects.Fires.ShouldHaveSingleItem();
    }

    // A household that turned Sugary off has no glucose watches judged: no fire however low she goes, on a
    // poll or on the clock. Nor does a person an owner never turned Sugary on for, or took it from, nor one
    // disabled or of a suspended household.
    [Theory]
    [InlineData("household")]
    [InlineData("her alone")]
    [InlineData("stopped")]
    public async Task WhileSugaryIsOff_NothingIsJudgedOrFired(string off)
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.WatchAsync("failing", """{"trigger":"sensor","state":"link_failing","for":{"minutes":5}}""");
        await using (var db = harness.Factory())
        {
            db.GlucoseLinks.Add(new GlucoseLink
            {
                UserId = SugaryServer.Her.UserId, TenantId = SugaryServer.Her.TenantId, PatientId = "p", LinkedAt = _start - TimeSpan.FromDays(1),
                LastSuccessAt = _start - TimeSpan.FromMinutes(1), LastFailure = GlucoseLinkFailure.CredentialsRefused, FailingSince = _start
            });
            await db.SaveChangesAsync();
        }

        await harness.PollAsync(100);
        switch (off)
        {
            case "household":
                harness.Server.SugaryOff.Off(SugaryServer.Her.TenantId);
                break;
            case "her alone":
                harness.Server.SugaryOff.PersonOff(SugaryServer.Her);
                break;
            default:
                harness.Server.SugaryOff.Stopped(SugaryServer.Her);
                break;
        }

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);
        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        await harness.Engine.TickAsync(CancellationToken.None);

        harness.Effects.Fires.ShouldBeEmpty();
        (await harness.RowAsync("low"))!.LastFiredAt.ShouldBeNull();
    }

    // Back on, the watches are judged at the next poll as if just written: what happened while off fires
    // nothing late — a low still going when it came back on included — and the next crossing fires as
    // before.
    [Fact]
    public async Task SugaryBackOn_ResumesAtTheNextPoll_WithNothingFiredLate()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.PollAsync(100);
        (await harness.StatesAsync("low")).ShouldHaveSingleItem().Holding.ShouldBe(false);

        harness.Server.SugaryOff.Off(SugaryServer.Her.TenantId);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(62);
        harness.Server.SugaryOff.Off(SugaryServer.Her.TenantId, off: false);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(61);

        harness.Effects.Fires.ShouldBeEmpty();
        (await harness.StatesAsync("low")).ShouldHaveSingleItem().Holding.ShouldBe(true);

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(90);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(65);
        harness.Effects.Fires.ShouldHaveSingleItem();
    }

    // As it runs: while off the poller asks nothing, so only the clock's pass reaches her watches, and that
    // is where what was judged of them is forgotten.
    [Fact]
    public async Task WhileOff_TheClocksPassForgetsWhatWasJudged_SoALowStillGoingAtResumeFiresNothing()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.PollAsync(100);

        harness.Server.SugaryOff.Off(SugaryServer.Her.TenantId);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Engine.TickAsync(CancellationToken.None);
        (await harness.StatesAsync("low")).ShouldBeEmpty();

        harness.Server.SugaryOff.Off(SugaryServer.Her.TenantId, off: false);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        harness.Effects.Fires.ShouldBeEmpty();
    }

    // A watch over her glucose is its writer's: disabled, theirs falls silent and her own does not. Sugary
    // merely off for them is no reason, since a parent who keeps no log may watch a child's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWatchSomebodyElseWrote_FallsSilentOnlyWhenNothingRunsForThem(bool stopped)
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("hers", """{"trigger":"glucose","below":70}""");
        await harness.WatchAsync("his", """{"trigger":"glucose","below":70}""", writer: SugaryServer.Him);
        await harness.PollAsync(100);
        if (stopped)
        {
            harness.Server.SugaryOff.Stopped(SugaryServer.Him);
        }
        else
        {
            harness.Server.SugaryOff.PersonOff(SugaryServer.Him);
        }

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);
        harness.Effects.FiredIds.ShouldBe(stopped ? ["hers"] : ["hers", "his"], ignoreOrder: true);

        // Enabled again, it is judged as if just written: a low still going fires nothing late.
        harness.Server.SugaryOff.Stopped(SugaryServer.Him, stopped: false);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);
        harness.Effects.Fires.Count.ShouldBe(stopped ? 1 : 2);
    }

    // Another household turning Sugary off changes nothing for hers.
    [Fact]
    public async Task AnotherHouseholdOff_LeavesHersJudged()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        harness.Server.SugaryOff.Off(SugaryServer.Neighbour.TenantId);

        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        harness.Effects.Fires.ShouldHaveSingleItem();
    }

    // A medical alarm must not go silent because the accounts service blinked: features that cannot be
    // read just now are taken as on.
    [Fact]
    public async Task FeaturesThatCannotBeReadJustNow_KeepTheWatchesJudged()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        harness.Server.SugaryOff.Off(SugaryServer.Her.TenantId);
        harness.Server.SugaryOff.Unreadable();

        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        harness.Effects.Fires.ShouldHaveSingleItem();
    }

    // The sensor on her is the latest started among those LibreLinkUp last listed.
    [Fact]
    public async Task Ending_FiresOnTheClock_ForTheSensorOnHer()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("ending", """{"trigger":"sensor","state":"ending","within":{"hours":24}}""");
        var lastSeen = _start - TimeSpan.FromMinutes(1);
        var activated = _start - TimeSpan.FromDays(14) + TimeSpan.FromHours(30);
        await using (var db = harness.Factory())
        {
            db.GlucoseSensors.AddRange(
                // Started after the one on her, but not listed by the last poll.
                sensor("gone", activated + TimeSpan.FromDays(1), lastSeen - TimeSpan.FromDays(1)),
                sensor("listed-too", activated - TimeSpan.FromDays(1), lastSeen),
                sensor("worn", activated, lastSeen));
            await db.SaveChangesAsync();
        }

        await harness.Engine.TickAsync(CancellationToken.None);
        harness.Clock.Advance(TimeSpan.FromHours(6));
        await harness.Engine.TickAsync(CancellationToken.None);

        harness.Effects.Fires.ShouldHaveSingleItem().Report.SensorEndsAt.ShouldBe(activated + TimeSpan.FromDays(14));

        static GlucoseSensor sensor(string serial, DateTimeOffset activatedAt, DateTimeOffset seen) => new()
        {
            UserId = SugaryServer.Her.UserId, TenantId = SugaryServer.Her.TenantId, Serial = serial, ActivatedAt = activatedAt, LastSeenAt = seen
        };
    }

    // A watch's hours are her household's: 12:00 UTC on Wednesday the 18th is Thursday 01:00 in Auckland and
    // Wednesday 13:00 on the server's (Madrid), where her phone, not opened since the household moved, still is.
    // The watch's delegation proves the household; while the accounts service cannot be asked, what it said last holds.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeConditions_AreReadOnTheHouseholdsClock_AndOnItsLastKnownOneWhileItCannotBeAsked(bool accountsAway)
    {
        await using var harness = await StartAsync();
        harness.Settings = () => new HouseholdSettings { TimeZone = "Pacific/Auckland" };
        await harness.PhoneSavedAsync("Europe/Madrid");
        await harness.WatchAsync("thursday", """{"trigger":"glucose","below":70}""",
            extra: ""","conditions":[{"condition":"time","weekday":["thu"]}]""", delegated: true);
        await harness.PollAsync(100);

        if (accountsAway)
        {
            harness.Settings = () => throw AccountsAway.Failure();
        }

        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        harness.Effects.Fires.ShouldHaveSingleItem().Watch.Zone.Id.ShouldBe("Pacific/Auckland");
    }

    // Its key retired, or written by a turn the agent signed nothing for.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TimeConditions_OfAWatchNothingProvesAHouseholdFor_AreReadOnTheZoneHerPhoneSaved(bool refused)
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("thursday", """{"trigger":"glucose","below":70}""",
            extra: ""","conditions":[{"condition":"time","weekday":["thu"]}]""", delegated: refused);
        harness.Settings = () => throw new HouseholdConfigRefusedException(new HouseholdConfigRefused(HouseholdConfigRefusal.Unproven, "no"));
        await harness.PhoneSavedAsync("Pacific/Auckland");

        await harness.PollAsync(100);
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.PollAsync(60);

        harness.Effects.Fires.ShouldHaveSingleItem();
    }

    // Through the poller against LibreLinkUp's wire: a fall below fires; an outage is "link failing"
    // and never "no readings".
    [Fact]
    public async Task ThePoller_HandsEachPollToHerWatches()
    {
        await using var harness = await StartAsync();
        await harness.WatchAsync("low", """{"trigger":"glucose","below":70}""");
        await harness.WatchAsync("failing", """{"trigger":"sensor","state":"link_failing","for":{"minutes":5}}""");
        await harness.WatchAsync("silent", """{"trigger":"sensor","state":"no_readings","for":{"minutes":5}}""");
        var connection = harness.Fake.AddAccount("ana@example.com", "pw").Follow("patient-1", "Ana", "García");
        connection.Latest = (new FakeLibreLinkUp.Point(harness.Now, 100), 3);
        await harness.LinkAsync(SugaryServer.Her, "ana@example.com", "pw", "patient-1");

        await nextMinuteAsync();
        connection.Latest = (new FakeLibreLinkUp.Point(harness.Now, 65), 2);
        await nextMinuteAsync();

        var (_, report) = harness.Effects.Fires.ShouldHaveSingleItem();
        report.Newest.ShouldBe(new SensorReading(harness.Now - TimeSpan.FromMinutes(1), 65, GlucoseTrend.Falling));

        connection.Down = true;
        foreach (var _ in Enumerable.Range(0, 20))
        {
            await nextMinuteAsync();
        }

        harness.Effects.FiredIds.ShouldBe(["low", "failing"]);
        harness.Fake.Unhandled.ShouldBeEmpty();

        async Task nextMinuteAsync()
        {
            harness.Clock.Advance(TimeSpan.FromMinutes(1));
            await harness.SweepAsync();
            await harness.Engine.TickAsync(CancellationToken.None);
        }
    }
}
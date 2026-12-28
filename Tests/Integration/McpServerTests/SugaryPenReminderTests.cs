using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Push;
using McpServerSugary.Reminders;
using McpServerSugary.Store;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// Her phone is told the day before a pen is due and again on the day, from the reminder hour on the
// home's clock, in the language the phone subscribed with. A Fiasp pen first used on 1 October and
// lasting 28 days is replaced on the 29th.
public class SugaryPenReminderTests
{
    private static readonly TimeZoneInfo _madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");

    private sealed class Harness(SugaryServer server, RecordingPushSender push, FakeTimeProvider clock, HashSet<string> live)
        : IAsyncDisposable
    {
        // The sessions the accounts service still vouches for; any other but Suspended has ended.
        public HashSet<string> LiveSessions => live;

        public SugaryServer Server => server;
        public RecordingPushSender Push => push;

        public PenReminders Reminders => server.Services.GetRequiredService<PenReminders>();

        // A wall time at home, on the day given.
        public void At(int day, int hour) =>
            clock.SetUtcNow(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 10, day, hour, 0, 0), _madrid));

        public async Task SubscribeAsync(
            string endpoint = "https://push.example.com/a", string language = "es", Account? person = null,
            string? session = null)
        {
            var client = server.As(person ?? SugaryServer.Her, sessionId: session);
            (await client.PutAsJsonAsync("/api/push/subscription", new
            {
                endpoint,
                p256dh = "key",
                auth = "secret",
                language
            })).EnsureSuccessStatusCode();
        }

        public async Task PenAsync(string insulin = "Fiasp", int days = 28, Account? person = null)
        {
            var client = server.As(person ?? SugaryServer.Her);
            (await client.PostAsJsonAsync("/api/pens", new { kind = "rapid", insulin, openedOn = "2026-10-01", days }))
                .EnsureSuccessStatusCode();
        }

        public async Task<IReadOnlyList<string>> EndpointsAsync()
        {
            await using var db = await server.Services.GetRequiredService<IDbContextFactory<SugaryDbContext>>()
                .CreateDbContextAsync();
            return await db.PushSubscriptions.IgnoreQueryFilters().Select(s => s.Endpoint).ToListAsync();
        }

        public ValueTask DisposeAsync() => server.DisposeAsync();
    }

    // A session of a household the operator suspended.
    private const string Suspended = "suspended";

    private static async Task<Harness> StartAsync(IReadOnlyDictionary<string, string>? householdZones = null)
    {
        var push = new RecordingPushSender();
        var clock = new FakeTimeProvider();
        var live = new HashSet<string>();
        var sessions = new Mock<ISessionAccounts>();
        sessions.Setup(s => s.SessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string user, string session, CancellationToken _) =>
                live.Contains(session)
                    ? new SessionStanding.Live(new ResolvedAccount(new Account("household-home", user), "Ana", "assertion"))
                    : session == Suspended
                        ? new SessionStanding.Suspended(new ResolvedAccount(new Account("household-home", user), "Ana", "assertion"))
                        : new SessionStanding.Ended());
        var server = await SugaryServer.StartAsync(
            householdZones: householdZones,
            configure: s => s with { WebPush = SugaryPushApiTests.Keys, PenReminderHour = 9 },
            services: services => services
                .AddSingleton<IPushMessageSender>(push)
                .AddSingleton(sessions.Object)
                .AddSingleton(sp => ActivatorUtilities.CreateInstance<PenReminders>(sp, new HomeCalendar(clock, _madrid))));
        return new Harness(server, push, clock, live);
    }

    private static string Title(JsonNode payload) => payload["title"]!.GetValue<string>();
    private static string Body(JsonNode payload) => payload["body"]!.GetValue<string>();

    [Fact]
    public async Task TheDayBefore_SheIsToldFromTheReminderHour()
    {
        await using var harness = await StartAsync();
        await harness.SubscribeAsync();
        await harness.PenAsync();

        harness.At(28, 8);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        harness.Push.Sent.ShouldBeEmpty();

        harness.At(28, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        var (endpoint, payload) = harness.Push.Sent.ShouldHaveSingleItem();
        endpoint.ShouldBe("https://push.example.com/a");
        Title(payload).ShouldBe("Mañana toca cambiar la pluma de Fiasp");
        Body(payload).ShouldBe("La empezaste el 1 de octubre y dura 28 días.");
        payload["tag"]!.GetValue<string>().ShouldBe("pen-rapid");
    }

    // Sugary off for her, or nothing run for her at all, her pens remind nobody; on again, they do.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APersonSugaryIsOffFor_IsRemindedOfNothing(bool stopped)
    {
        await using var harness = await StartAsync();
        await harness.SubscribeAsync();
        await harness.PenAsync();
        setOff(true);

        harness.At(28, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        harness.Push.Sent.ShouldBeEmpty();

        setOff(false);
        harness.At(28, 10);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        harness.Push.Sent.ShouldHaveSingleItem();

        void setOff(bool off)
        {
            if (stopped)
            {
                harness.Server.SugaryOff.Stopped(SugaryServer.Her, off);
            }
            else
            {
                harness.Server.SugaryOff.PersonOff(SugaryServer.Her, off);
            }
        }
    }

    // Suspended since the list of whom to leave alone was read: her phone is told nothing and is still hers when the
    // household is resumed.
    [Fact]
    public async Task APhoneOfASuspendedHousehold_IsToldNothing_AndKept()
    {
        await using var harness = await StartAsync();
        await harness.SubscribeAsync(session: Suspended);
        await harness.PenAsync();

        harness.At(28, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        harness.Push.Sent.ShouldBeEmpty();
        (await harness.EndpointsAsync()).ShouldHaveSingleItem();
    }

    // A household keeps its own clock, and so do its pens: the neighbour's household is in New York, so
    // the reminder hour is nine there — not nine on the deployment's clock, which is three in the
    // night in New York — and "tomorrow" is New York's tomorrow.
    [Fact]
    public async Task APensReminder_ComesAtTheReminderHourOnItsOwnersHouseholdsClock()
    {
        await using var harness = await StartAsync(
            new Dictionary<string, string> { [SugaryServer.Neighbour.TenantId] = "America/New_York" });
        await harness.SubscribeAsync(language: "en", person: SugaryServer.Neighbour);
        await harness.PenAsync(person: SugaryServer.Neighbour);

        harness.At(28, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        harness.Push.Sent.ShouldBeEmpty("09:00 in Madrid is 04:00 in New York");

        harness.At(28, 15);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        Title(harness.Push.Sent.ShouldHaveSingleItem().Payload).ShouldBe("Change your Fiasp pen tomorrow");
    }

    // A phone hears its person's reminders while the session that subscribed it lives: signed out from
    // the account page — a lost phone — or its person disabled, it is told nothing about their pens and
    // is dropped.
    [Fact]
    public async Task APhoneWhoseSessionEnded_IsToldNothing_AndDropped()
    {
        await using var harness = await StartAsync();
        harness.LiveSessions.Add("laptop");
        await harness.SubscribeAsync("https://push.example.com/lost", session: "lost-phone");
        await harness.SubscribeAsync("https://push.example.com/laptop", session: "laptop");
        await harness.PenAsync();

        harness.At(28, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        harness.Push.Sent.Select(s => s.Endpoint).ShouldBe(["https://push.example.com/laptop"]);
        (await harness.EndpointsAsync()).ShouldBe(["https://push.example.com/laptop"]);
    }

    // A pen is one person's, and so is a phone that subscribed: each reminder reaches its pen's
    // owner's phones and nobody else's in the household.
    [Fact]
    public async Task APensReminder_ReachesItsOwnersPhonesOnly()
    {
        await using var harness = await StartAsync();
        await harness.SubscribeAsync("https://push.example.com/hers", "en");
        await harness.SubscribeAsync("https://push.example.com/his", "en", SugaryServer.Him);
        await harness.PenAsync(insulin: "Fiasp");
        await harness.PenAsync(insulin: "Humalog", days: 27, person: SugaryServer.Him);

        harness.At(27, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        harness.At(28, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        harness.Push.Sent.Select(s => $"{s.Endpoint} {Title(s.Payload)}").ShouldBe(
        [
            "https://push.example.com/his Change your Humalog pen tomorrow",
            "https://push.example.com/his Time for a new Humalog pen",
            "https://push.example.com/hers Change your Fiasp pen tomorrow"
        ], ignoreOrder: true);
    }

    // Everybody told in a pass was remembered in one write at its end, which one row gone meanwhile undid whole.
    [Fact]
    public async Task APenDeletedWhileItsReminderGoesOut_HasNobodyElseToldAgain()
    {
        await using var harness = await StartAsync();
        await harness.SubscribeAsync("https://push.example.com/hers", "en");
        await harness.SubscribeAsync("https://push.example.com/his", "en", SugaryServer.Him);
        await harness.PenAsync();
        await harness.PenAsync(insulin: "Humalog", person: SugaryServer.Him);
        harness.Push.Fails = endpoint =>
        {
            if (endpoint.EndsWith("hers", StringComparison.Ordinal))
            {
                using var db = harness.Server.Services.GetRequiredService<IDbContextFactory<SugaryDbContext>>().CreateDbContext();
                db.Pens.IgnoreQueryFilters().Where(p => p.UserId == SugaryServer.Her.UserId).ExecuteDelete();
            }

            return null;
        };

        harness.At(28, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        harness.Push.Sent.Select(s => s.Endpoint)
            .ShouldBe(["https://push.example.com/hers", "https://push.example.com/his"], ignoreOrder: true);
    }

    // Stopped partway through a pass, what was told already is not told again by the next server.
    [Fact]
    public async Task AStopPartwayThroughAPass_HasNobodyToldTwice()
    {
        await using var harness = await StartAsync();
        await harness.SubscribeAsync("https://push.example.com/hers", "en");
        await harness.SubscribeAsync("https://push.example.com/his", "en", SugaryServer.Him);
        await harness.PenAsync();
        await harness.PenAsync(insulin: "Humalog", person: SugaryServer.Him);
        harness.Push.Fails = _ => harness.Push.Sent.Count == 1 ? new OperationCanceledException() : null;

        harness.At(28, 9);
        await Should.ThrowAsync<OperationCanceledException>(() => harness.Reminders.RemindAsync(CancellationToken.None));
        harness.Push.Fails = null;
        await harness.Reminders.RemindAsync(CancellationToken.None);

        harness.Push.Sent.Select(s => s.Endpoint)
            .ShouldBe(["https://push.example.com/hers", "https://push.example.com/his"], ignoreOrder: true);
    }

    // Asked every quarter of an hour, she is told once a day, and once more on the day.
    [Fact]
    public async Task EachReminder_IsSentOnce()
    {
        await using var harness = await StartAsync();
        await harness.SubscribeAsync(language: "en");
        await harness.PenAsync();

        harness.At(28, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        harness.At(29, 10);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        harness.At(29, 18);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        harness.Push.Sent.Select(s => Title(s.Payload))
            .ShouldBe(["Change your Fiasp pen tomorrow", "Time for a new Fiasp pen"]);
        Body(harness.Push.Sent[1].Payload).ShouldBe("It's been 28 days since you started it on 1 October.");
    }

    // With nobody subscribed the reminder waits for a phone, rather than being spent on none.
    [Fact]
    public async Task AReminderNobodyHeard_IsSentWhenAPhoneSubscribes()
    {
        await using var harness = await StartAsync();
        await harness.PenAsync();

        harness.At(29, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);
        await harness.SubscribeAsync();
        harness.At(29, 12);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        Title(harness.Push.Sent.ShouldHaveSingleItem().Payload).ShouldBe("Toca una pluma nueva de Fiasp");
    }

    // A phone that uninstalled the app is forgotten; the others still hear.
    [Fact]
    public async Task ASubscriptionThePushServiceSaysIsGone_IsForgotten()
    {
        await using var harness = await StartAsync();
        await harness.SubscribeAsync("https://push.example.com/old");
        await harness.SubscribeAsync("https://push.example.com/new");
        await harness.PenAsync();
        harness.Push.Gone.Add("https://push.example.com/old");

        harness.At(29, 9);
        await harness.Reminders.RemindAsync(CancellationToken.None);

        harness.Push.Sent.ShouldHaveSingleItem().Endpoint.ShouldBe("https://push.example.com/new");
        (await harness.EndpointsAsync()).ShouldBe(["https://push.example.com/new"]);
    }
}
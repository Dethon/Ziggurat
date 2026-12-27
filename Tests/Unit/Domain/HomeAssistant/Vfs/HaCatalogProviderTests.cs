using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.Exceptions;
using Domain.Tools.HomeAssistant.Vfs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using static Tests.Unit.Domain.HomeAssistant.Vfs.FakeHaClient;

namespace Tests.Unit.Domain.HomeAssistant.Vfs;

public class HaCatalogProviderTests
{
    // An entity hidden in Home Assistant's registry is off its own dashboards, and the states
    // endpoint still lists it. The wake button the TV's turn_on automation presses was one: listed
    // under the TV's room, the model pressed it by hand and then went looking for what else it
    // needed. Hidden means hidden from the agent too — it never enters the catalog, so no tree,
    // no index line and no path resolves to it.
    [Fact]
    public async Task GetAsync_AnEntityTheRegistryHides_IsLeftOutOfTheCatalog()
    {
        var client = new FakeHaClient
        {
            States = { Entity("light.kitchen", "off"), Entity("button.tv_wake", "unknown") },
            AreaTemplateJson =
                """{"areas":[{"id":"salon","name":"Salón","entities":["light.kitchen","button.tv_wake"]}],"hidden":["button.tv_wake"]}"""
        };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider());

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.Entities.Select(e => e.EntityId).ShouldBe(["light.kitchen"]);
        catalog.EntityIdsInArea("salon").ShouldBe(["light.kitchen"]);
    }

    // What holds for the TV holds for anything that chooses: a receiver's `source_list` and a
    // select's `options` leave the states endpoint with the entity going unavailable. Home
    // Assistant's entity registry persists both as the entity's capabilities, so an unavailable
    // entity serving no choice list gets the registry's — and only the choice lists, not the rest
    // of what the registry holds, because the index line is what the read is for.
    [Fact]
    public async Task GetAsync_AnUnavailableEntityServingNoChoices_ListsTheRegistrysCapabilities()
    {
        var client = new FakeHaClient
        {
            States =
            {
                Entity("media_player.receiver", "unavailable"),
                Entity("select.mop_mode", "unavailable", ("restored", JsonValue.Create(true)))
            },
            Registry =
            {
                ["media_player.receiver"] = Capabilities("media_player.receiver", new JsonObject { ["source_list"] = new JsonArray("TV", "Bluetooth") }),
                ["select.mop_mode"] = Capabilities("select.mop_mode", new JsonObject { ["options"] = new JsonArray("standard", "deep"), ["min"] = 1 })
            }
        };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider());

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.EntityById("media_player.receiver")!.Attributes["source_list"]!.AsArray()
            .Select(v => v!.GetValue<string>()).ShouldBe(["TV", "Bluetooth"]);
        var select = catalog.EntityById("select.mop_mode")!;
        select.Attributes["options"]!.AsArray().Select(v => v!.GetValue<string>()).ShouldBe(["standard", "deep"]);
        select.Attributes.ShouldNotContainKey("min");
        select.Attributes.ShouldContainKey("restored");
        client.RegistryReads.ShouldHaveSingleItem().ShouldBe(["media_player.receiver", "select.mop_mode"], ignoreOrder: true);
    }

    // An available entity is taken at its word: a list it serves is never widened from the
    // registry, which is read once for every entity whatever their state (for their platforms).
    [Fact]
    public async Task GetAsync_AnAvailableEntity_KeepsTheListItServes()
    {
        var client = new FakeHaClient
        {
            States =
            {
                Entity("media_player.receiver", "on", ("source_list", new JsonArray("TV"))),
                Entity("light.kitchen", "off"),
                Entity("select.mop_mode", "unavailable", ("options", new JsonArray("standard")))
            },
            Registry = { ["media_player.receiver"] = Capabilities("media_player.receiver", new JsonObject { ["source_list"] = new JsonArray("TV", "Bluetooth") }) }
        };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider());

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.EntityById("media_player.receiver")!.Attributes["source_list"]!.AsArray().Count.ShouldBe(1);
        client.RegistryReads.ShouldHaveSingleItem()
            .ShouldBe(["media_player.receiver", "light.kitchen", "select.mop_mode"], ignoreOrder: true);
    }

    // Which integration provides an entity decides which of its actions Home Assistant carries out
    // (HaActionResolver), and only the registry says it: one read for every entity in the catalog
    // stamps each with its platform. An entity the registry does not know keeps none.
    [Fact]
    public async Task GetAsync_StampsEveryEntityWithItsPlatform_FromOneRegistryRead()
    {
        var client = new FakeHaClient
        {
            States = { Entity("climate.hab_fran", "heat"), Entity("climate.fran_s_office", "off"), Entity("sun.sun", "above_horizon") },
            Registry =
            {
                ["climate.hab_fran"] = new HaRegistryEntry { EntityId = "climate.hab_fran", Platform = "evohome" },
                ["climate.fran_s_office"] = new HaRegistryEntry { EntityId = "climate.fran_s_office", Platform = "melcloud" }
            }
        };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider());

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.EntityById("climate.hab_fran")!.Platform.ShouldBe("evohome");
        catalog.EntityById("climate.fran_s_office")!.Platform.ShouldBe("melcloud");
        catalog.EntityById("sun.sun")!.Platform.ShouldBeNull();
        client.RegistryReads.ShouldHaveSingleItem().Count.ShouldBe(3);
    }

    [Fact]
    public async Task GetAsync_ARegistryReadThatFails_LeavesTheEntitiesAsServed_KeepsTheCatalog_AndWarns()
    {
        var client = new FakeHaClient
        {
            States = { Entity("media_player.receiver", "unavailable"), Entity("light.kitchen", "off") },
            RegistryFailure = new HttpRequestException("websocket unreachable"),
            TimeZone = "Europe/Madrid"
        };
        var log = new CapturingLoggerProvider(LogLevel.Warning);
        var provider = new HaCatalogProvider(
            () => client, new FakeTimeProvider(), logger: new Logger<HaCatalogProvider>(new LoggerFactory([log])));

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.Entities.Count.ShouldBe(2);
        catalog.EntityById("media_player.receiver")!.Attributes.ShouldNotContainKey("source_list");
        catalog.Entities.ShouldAllBe(e => e.Platform == null);
        log.Messages.ShouldHaveSingleItem().ShouldContain("registry");
    }

    // The living-room TV goes `unavailable` seconds into standby, and the states endpoint then
    // serves its remote with a friendly name and its features, nothing else — no `activity_list`,
    // at the one moment the apps are asked for ("turn on the TV and put Plex"). Home Assistant keeps
    // the apps in the Android TV Remote entry's options, which the catalog reads back for exactly
    // the remotes that serve no list: nothing remembered from a warmer moment, nothing the set has
    // to be on for. The entry is the one the registry names for the remote, because the
    // integration's own entities are nowhere while the set is off at the home's start — a real
    // index built four minutes after a restart listed the TV with no apps for that reason.
    [Fact]
    public async Task GetAsync_AnAndroidTvRemoteServingNoApps_ListsTheOnesItsEntryIsConfiguredWith()
    {
        var client = new FakeHaClient
        {
            States = { Entity("remote.tv", "unavailable", ("supported_features", JsonValue.Create(4))) },
            Registry = { ["remote.tv"] = AndroidTv("remote.tv", "entry-1") },
            AndroidTvApps = { ["entry-1"] = ["Plex", "Netflix"] }
        };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider());

        var catalog = await provider.GetAsync(CancellationToken.None);

        var remote = catalog.EntityById("remote.tv").ShouldNotBeNull();
        remote.State.ShouldBe("unavailable");
        remote.Attributes["activity_list"]!.AsArray().Select(v => v!.GetValue<string>()).ShouldBe(["Plex", "Netflix"]);
        remote.Attributes["supported_features"]!.GetValue<int>().ShouldBe(4);
    }

    // A remote that serves its list is taken at its word: the options are not read, so a home with
    // the TV on costs no flow per catalog build. And only that integration's remotes are asked —
    // another platform's options flow is a different form, and its media player is no remote.
    [Fact]
    public async Task GetAsync_ARemoteServingItsApps_OrOfAnotherPlatform_OpensNoFlow()
    {
        var client = new FakeHaClient
        {
            States =
            {
                Entity("remote.tv", "on", ("activity_list", new JsonArray("Plex"))),
                Entity("remote.hub", "unavailable"),
                Entity("media_player.tv", "unavailable")
            },
            Registry =
            {
                ["remote.tv"] = AndroidTv("remote.tv", "entry-1"),
                ["remote.hub"] = new HaRegistryEntry { EntityId = "remote.hub", Platform = "harmony", ConfigEntryId = "entry-2" },
                ["media_player.tv"] = AndroidTv("media_player.tv", "entry-1")
            },
            AndroidTvApps = { ["entry-1"] = ["Plex", "DAZN"], ["entry-2"] = ["Watch TV"] }
        };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider());

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.EntityById("remote.tv")!.Attributes["activity_list"]!.AsArray().Count.ShouldBe(1);
        catalog.EntityById("remote.hub")!.Attributes.ShouldNotContainKey("activity_list");
        catalog.EntityById("media_player.tv")!.Attributes.ShouldNotContainKey("activity_list");
        client.AndroidTvAppsReads.ShouldBeEmpty();
    }

    // The options are a convenience for one index line, not the catalog's substance: a read that
    // fails leaves the remote as the states endpoint served it and the catalog whole, said once in
    // the log rather than blanking the mount for the failure TTL.
    [Fact]
    public async Task GetAsync_AnAppsReadThatFails_LeavesTheRemoteAsServed_KeepsTheCatalog_AndWarns()
    {
        var client = new FakeHaClient
        {
            States = { Entity("remote.tv", "unavailable"), Entity("light.kitchen", "off") },
            Registry = { ["remote.tv"] = AndroidTv("remote.tv", "entry-1") },
            AndroidTvAppsFailure = new HttpRequestException("options unreachable"),
            TimeZone = "Europe/Madrid"
        };
        var log = new CapturingLoggerProvider(LogLevel.Warning);
        var provider = new HaCatalogProvider(
            () => client, new FakeTimeProvider(), logger: new Logger<HaCatalogProvider>(new LoggerFactory([log])));

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.Entities.Count.ShouldBe(2);
        catalog.EntityById("remote.tv")!.Attributes.ShouldNotContainKey("activity_list");
        log.Messages.ShouldHaveSingleItem().ShouldContain("remote.tv");
    }

    // A served action with the same name as one Home Assistant publishes replaces it rather than
    // sitting beside it: the calendar's create_event is served here (Home Assistant's own cannot
    // take a recurrence rule), and two definitions of one action file would resolve to whichever
    // came first.
    [Fact]
    public async Task GetAsync_ExtraServiceWithTheSameName_ReplacesTheHomeAssistantOne()
    {
        var client = new FakeHaClient
        {
            Services =
            {
                Service("calendar", "create_event", DomainTarget("calendar"), ("summary", new HaServiceField())),
                Service("calendar", "get_events", DomainTarget("calendar"))
            }
        };
        var served = Service("calendar", "create_event", DomainTarget("calendar"),
            ("summary", new HaServiceField()), ("rrule", new HaServiceField()));
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider(), extraServices: [served]);

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.Services.Count.ShouldBe(2);
        catalog.Services.Single(s => s.Service == "create_event").Fields.Keys.ShouldContain("rrule");
    }

    // A zone this runtime cannot resolve, or a config read that fails, leaves the zone unknown
    // rather than blanking the catalog: the mount stays usable and the summary buckets on UTC. It
    // is said once in the log, because otherwise the only trace is a `bucket_zone: UTC` in a payload.
    [Theory]
    [InlineData("Nowhere/Nowhere", false)]
    [InlineData(null, false)]
    [InlineData("Europe/Madrid", true)]
    public async Task GetAsync_AnUnknownOrUnreadableZone_LeavesItNull_KeepsTheCatalog_AndWarns(string? zone, bool fails)
    {
        var client = new FakeHaClient
        {
            States = { Entity("light.kitchen", "off") },
            TimeZone = zone,
            TimeZoneFailure = fails ? new HttpRequestException("config unreachable") : null
        };
        var log = new CapturingLoggerProvider(LogLevel.Warning);
        var provider = new HaCatalogProvider(
            () => client, new FakeTimeProvider(), logger: new Logger<HaCatalogProvider>(new LoggerFactory([log])));

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.Entities.Count.ShouldBe(1);
        catalog.HomeZone.ShouldBeNull();
        log.Messages.ShouldHaveSingleItem().ShouldContain("UTC");
    }

    [Fact]
    public async Task GetAsync_SuccessfulButEmpty_CachesForFullTtl()
    {
        var client = new CountingClient(); // no states, but the call succeeds (not a failure)
        var time = new FakeTimeProvider();
        var provider = new HaCatalogProvider(() => client, time);

        await provider.GetAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(60)); // past the 30s failure TTL
        await provider.GetAsync(CancellationToken.None);

        client.StateCalls.ShouldBe(1);
    }

    [Fact]
    public async Task GetAsync_AfterFailure_RepollsOnceFailureTtlElapses()
    {
        var client = new FlakyClient { States = { Entity("light.kitchen", "off") } };
        var time = new FakeTimeProvider();
        var provider = new HaCatalogProvider(() => client, time);

        // A home that cannot be asked is not a home with nothing in it: every listing said the second.
        (await Should.ThrowAsync<HomeAssistantException>(() => provider.GetAsync(CancellationToken.None)))
            .Message.ShouldBe("Home Assistant can't be reached: HA down");
        client.StateCalls.ShouldBe(1);

        time.Advance(TimeSpan.FromSeconds(15)); // within the failure TTL — said again, not asked again
        await Should.ThrowAsync<HomeAssistantException>(() => provider.GetAsync(CancellationToken.None));
        client.StateCalls.ShouldBe(1);

        time.Advance(TimeSpan.FromSeconds(30)); // past the failure TTL — re-polls, now recovered
        client.Throw = false;
        (await provider.GetAsync(CancellationToken.None)).Entities.Count.ShouldBe(1);
        client.StateCalls.ShouldBe(2);
    }

    // A host switched off answers nothing, and the client gives up as a cancellation nobody asked for. A refusal of
    // Home Assistant's own keeps its words and its kind.
    [Fact]
    public async Task GetAsync_TimedOutOrRefused_SaysWhich()
    {
        var silent = new FlakyClient { Failure = new TaskCanceledException("gave up", new TimeoutException("no answer in 30 s")) };
        var refused = new FlakyClient { Failure = new HomeAssistantUnauthorizedException("Home Assistant rejected the access token (401).") };

        (await Should.ThrowAsync<HomeAssistantException>(() =>
                new HaCatalogProvider(() => silent, new FakeTimeProvider()).GetAsync(CancellationToken.None)))
            .Message.ShouldBe("Home Assistant can't be reached: no answer in 30 s");
        await Should.ThrowAsync<HomeAssistantUnauthorizedException>(() =>
            new HaCatalogProvider(() => refused, new FakeTimeProvider()).GetAsync(CancellationToken.None));
    }

    // An HttpClient giving up is a cancellation nobody asked for, and of a read the catalog does without it is one more
    // failure: the home answered for its entities.
    [Theory]
    [InlineData("zone")]
    [InlineData("descriptions")]
    [InlineData("registry")]
    [InlineData("apps")]
    public async Task GetAsync_ASideReadThatTimesOut_KeepsTheCatalog(string read)
    {
        var gaveUp = new TaskCanceledException("gave up", new TimeoutException("no answer in 30 s"));
        var client = new FakeHaClient
        {
            States = { Entity("remote.tv", "unavailable") },
            Registry = { ["remote.tv"] = AndroidTv("remote.tv", "entry-1") },
            TimeZoneFailure = read == "zone" ? gaveUp : null,
            ServiceTextsFailure = read == "descriptions" ? gaveUp : null,
            RegistryFailure = read == "registry" ? gaveUp : null,
            AndroidTvAppsFailure = read == "apps" ? gaveUp : null
        };

        var catalog = await new HaCatalogProvider(() => client, new FakeTimeProvider()).GetAsync(CancellationToken.None);

        catalog.Entities.ShouldHaveSingleItem().EntityId.ShouldBe("remote.tv");
    }

    // The caller's own cancellation ends the build, and nothing is kept of it: it is not a home without a zone.
    [Fact]
    public async Task GetAsync_CancelledDuringASideRead_PropagatesAndKeepsNothing()
    {
        using var caller = new CancellationTokenSource();
        var client = new CancelledInTheZoneRead(caller) { States = { Entity("light.kitchen", "off") }, TimeZone = "Europe/Madrid" };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider());

        await Should.ThrowAsync<OperationCanceledException>(() => provider.GetAsync(caller.Token));

        (await provider.GetAsync(CancellationToken.None)).HomeZone.ShouldNotBeNull();
    }

    // An answer that cannot be read is a home that answered: told as away, a fault of ours would read as an outage.
    [Fact]
    public async Task GetAsync_AnsweredWithWhatCannotBeRead_IsNotAHomeThatIsAway()
    {
        var garbled = new FlakyClient { Failure = new JsonException("'<' is an invalid start of a value.") };
        var provider = new HaCatalogProvider(() => garbled, new FakeTimeProvider());

        await Should.ThrowAsync<JsonException>(() => provider.GetAsync(CancellationToken.None));
        await Should.ThrowAsync<JsonException>(() => provider.GetAsync(CancellationToken.None));

        garbled.StateCalls.ShouldBe(1);
    }

    [Fact]
    public async Task GetAsync_Cancelled_PropagatesAndDoesNotPoisonCache()
    {
        var client = new CancellingClient { States = { Entity("light.kitchen", "off") } };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider());

        // Cancellation must propagate, not be swallowed into an empty catalog cached for the failure TTL.
        await Should.ThrowAsync<OperationCanceledException>(() => provider.GetAsync(CancellationToken.None));

        // Cache wasn't poisoned: the next call rebuilds and yields the real catalog (no blind window).
        (await provider.GetAsync(CancellationToken.None)).Entities.Count.ShouldBe(1);
        client.StateCalls.ShouldBe(2);
    }

    private sealed class CountingClient : FakeHaClient
    {
        public int StateCalls { get; private set; }
        public override Task<IReadOnlyList<HaEntityState>> ListStatesAsync(CancellationToken ct = default)
        {
            StateCalls++;
            return base.ListStatesAsync(ct);
        }
    }

    private sealed class FlakyClient : FakeHaClient
    {
        public int StateCalls { get; private set; }
        public bool Throw { get; set; } = true;
        public Exception Failure { get; init; } = new HttpRequestException("HA down");

        public override Task<IReadOnlyList<HaEntityState>> ListStatesAsync(CancellationToken ct = default)
        {
            StateCalls++;
            return Throw ? throw Failure : base.ListStatesAsync(ct);
        }
    }

    private sealed class CancelledInTheZoneRead(CancellationTokenSource caller) : FakeHaClient
    {
        public override async Task<string?> GetTimeZoneAsync(CancellationToken ct = default)
        {
            await caller.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return await base.GetTimeZoneAsync(ct);
        }
    }

    private sealed class CancellingClient : FakeHaClient
    {
        public int StateCalls { get; private set; }
        private bool _cancel = true;

        public override Task<IReadOnlyList<HaEntityState>> ListStatesAsync(CancellationToken ct = default)
        {
            StateCalls++;
            if (!_cancel)
            {
                return base.ListStatesAsync(ct);
            }
            _cancel = false;
            throw new OperationCanceledException();
        }
    }

    // On Home Assistant 2026.11.3 `/api/services` said almost nothing about a service (9 of 275 on
    // the live home carried a description): its words are translations, served over the WebSocket.
    // `--help` is where the model reads what an argument means — the radiator's `--duration` was a
    // bare TEXT, and "0 = until the next scheduled setpoint" would have spared it an hour computed
    // by hand. They fill only what the catalog left blank, and never a served action's own.
    [Fact]
    public async Task GetAsync_FillsServiceAndFieldDescriptions_FromHomeAssistantsTranslations()
    {
        var client = new FakeHaClient
        {
            States = { Entity("climate.hab_fran", "heat") },
            Services =
            {
                Service("evohome", "set_zone_override", AnyEntityTarget(),
                    ("duration", new HaServiceField()), ("setpoint", new HaServiceField { Description = "Published." })),
                Service("climate", "turn_off", AnyEntityTarget())
            },
            ServiceTexts =
            {
                ["evohome.set_zone_override"] = new HaServiceText
                {
                    Description = "Overrides a zone's setpoint.",
                    Fields = new Dictionary<string, string>
                    {
                        ["duration"] = "If 0 the change is until the next scheduled setpoint.",
                        ["setpoint"] = "Translated."
                    }
                }
            }
        };
        var served = new HaServiceDefinition { Domain = "climate", Service = "turn_on", Description = "Our own." };
        var provider = new HaCatalogProvider(() => client, new FakeTimeProvider(), [served]);

        var catalog = await provider.GetAsync(CancellationToken.None);

        var overrideAction = catalog.Services.Single(s => s.Service == "set_zone_override");
        overrideAction.Description.ShouldBe("Overrides a zone's setpoint.");
        overrideAction.Fields["duration"].Description.ShouldBe("If 0 the change is until the next scheduled setpoint.");
        overrideAction.Fields["setpoint"].Description.ShouldBe("Published.");
        catalog.Services.Single(s => s.Service == "turn_off").Description.ShouldBeNull();
        catalog.Services.Single(s => s.Service == "turn_on").Description.ShouldBe("Our own.");
        client.ServiceTextReads.ShouldHaveSingleItem().ShouldBe(["climate", "evohome"], ignoreOrder: true);
    }

    [Fact]
    public async Task GetAsync_ATranslationReadThatFails_KeepsTheCatalog_AndWarns()
    {
        var client = new FakeHaClient
        {
            States = { Entity("climate.hab_fran", "heat") },
            Services = { Service("climate", "turn_off", AnyEntityTarget()) },
            ServiceTextsFailure = new HttpRequestException("websocket unreachable"),
            TimeZone = "Europe/Madrid"
        };
        var log = new CapturingLoggerProvider(LogLevel.Warning);
        var provider = new HaCatalogProvider(
            () => client, new FakeTimeProvider(), logger: new Logger<HaCatalogProvider>(new LoggerFactory([log])));

        var catalog = await provider.GetAsync(CancellationToken.None);

        catalog.Services.ShouldHaveSingleItem().Description.ShouldBeNull();
        log.Messages.ShouldHaveSingleItem().ShouldContain("descriptions");
    }
}
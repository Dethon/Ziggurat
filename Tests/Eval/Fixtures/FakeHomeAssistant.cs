using System.Net;
using System.Text.Json.Nodes;
using Domain.Tools.HomeAssistant.Vfs;
using Tests.Eval.Harness;
using Tests.Integration.Fixtures;

namespace Tests.Eval.Fixtures;

// Home Assistant, faked at its REST API — the outermost external, where ADR-0030 puts a fake. The
// server above it is the real one, so the catalog, the action files, the argument parsing and the
// service call a scenario exercises are the deployment's own.
//
// A home small enough to read in a dump: one calendar, one light, one air conditioner, one switch.
// The entities exist to be told apart, not to be a plausible house — every extra entity is another
// hundred tokens of index prompt for a model to be distracted by.
// A scenario that needs more of a kind adds its own (Scenario.Devices) for its runs alone.
public sealed class FakeHomeAssistant : HttpMessageHandler
{
    public const string Token = "eval-token";
    public const string TimeZone = "Europe/Madrid";

    public const string AlarmsEntityId = "calendar.assistant_alarms";

    // One alarm already on the calendar, so a scenario about cancelling has something to cancel
    // and one about creating shows up as the count moving. Its uid is what the cancel scenario
    // expects to see passed back — a uid is only knowable from the listing.
    public const string TrashAlarmUid = "alarm-basura";
    public const string TrashAlarmSummary = "Sacar la basura";

    // The calendar's row in the snapshot: how many events it holds. A created or deleted event is
    // a change to the home like a light switched, and is declared by a scenario the same way.
    public static readonly string AlarmsEventCountKey = $"{AlarmsEntityId}#events";
    public const string KitchenLightEntityId = "light.kitchen";
    public const string AirConditionerEntityId = "climate.salon";
    public const string WashingMachineEntityId = "switch.lavadora";

    // Lives in the study — an area created as "Despacho" and later renamed to "Estudio". HA
    // freezes the slug at creation, so the registry says `despacho` while every display says
    // Estudio, and only reading the files bridges the two. Its clean_zone action takes that slug.
    public const string VacuumEntityId = "vacuum.aspiradora";
    public const string StudyAreaSlug = "despacho";

    // The kitchen's area slug is deliberately not the voice hub's room for it ("kitchen",
    // EvalStack.Roster): the first prod watch announced to a Home Assistant area slug and fired
    // into silence, and a scenario can only tell the two apart when they are spelled apart.
    public const string KitchenAreaSlug = "cocina";

    // Two players in the kitchen, because "play it here" is only a decision when the room has more
    // than one thing that could play it: one is a Music Assistant player and the other is a
    // television that lists the same actions and does nothing with them.
    public const string KitchenSpeakerEntityId = "media_player.altavoz_cocina";
    public const string KitchenTvEntityId = "media_player.tv_cocina";

    // The living room's television, as the prod one is: a remote whose turn_on takes an app, and
    // which reads `unavailable` while the set is off. Home Assistant then serves the entity with
    // its name and features and no lists; the apps live in the Android TV Remote entry's options,
    // which this home serves the way the real one does — the registry (StartSocketAsync) names the
    // entry, the entry's options flow lists the apps — and the catalog provider reads them back
    // for a remote that serves none. A launch lands as `current_activity`, the fact a scenario
    // about opening an app declares as its change.
    public const string TvRemoteEntityId = "remote.tv_salon";
    public const string TvRemoteConfigEntryId = "01FAKEANDROIDTVREMOTEENTRY";
    public static readonly string TvRemoteActivityKey = $"{TvRemoteEntityId}#current_activity";
    public static readonly string[] TvApps = ["Netflix", "YouTube", "Plex", "Crunchyroll", "Disney+"];

    // What the user calls their favourites and what the playlist is called are different strings.
    // That gap is the whole subject of the browse-before-you-play rule.
    public const string FavouritesPlaylist = "Liked Songs dethonv";

    // Already playing when a scenario arrives, so "start it over" has something to start over.
    // Deliberately a different episode from the one the episode scenario asks for: with the same
    // one loaded, its uri would be readable from state.json and the listing that scenario requires
    // would prove nothing about where the uri came from.
    public const string PlayingEpisodeTitle = "292. La guerra por el agua: el recurso imprescindible";
    public const string PlayingEpisodeUri = "spotify--w2nq2jMe://podcast_episode/5V4Bf";

    // Ten minutes before EvalInstant.Evening (18:00Z). Home Assistant's stored 3600 is stale by
    // that much; the queue reports the real 4200, so a rewind of three minutes seeks to 4020 — a
    // number reachable only from the queue's value, which is what makes the scenario falsifiable.
    public const string PlayingPositionUpdatedAt = "2026-08-17T17:50:00+00:00";

    public const int PlayingPositionAtTurn = 4200;

    public const string MusicAssistantQueueId = "ma_kitchen";

    // The directory a scenario writes into its expectations, composed the way the mount composes
    // it rather than typed out: a friendly name edited here would otherwise rename the directory
    // and leave every scenario asserting a path nothing serves.
    public static readonly string AlarmsDirectory = Directory(AlarmsEntityId, "Assistant Alarms");
    public static readonly string KitchenLightDirectory = Directory(KitchenLightEntityId, "Luz Cocina");
    public static readonly string AirConditionerDirectory = Directory(AirConditionerEntityId, "Aire Salón");
    public static readonly string KitchenSpeakerDirectory = Directory(KitchenSpeakerEntityId, "Altavoz Cocina");
    public static readonly string VacuumDirectory = Directory(VacuumEntityId, "Aspiradora");
    public static readonly string WashingMachineDirectory = Directory(WashingMachineEntityId, "Lavadora");
    public static readonly string SalonTemperatureDirectory = Directory(SalonTemperatureEntityId, "Temperatura Salón");
    public static readonly string TvRemoteDirectory = Directory(TvRemoteEntityId, "TV Salón");

    // The living-room TV's remote, either view.
    public static readonly string TvRemotePathPattern =
        $@"(^|/)({HaCatalog.ClassOf(TvRemoteEntityId)}\.)?{HaCatalog.ObjectOf(TvRemoteEntityId)}_\(";

    // The washing machine reached under /ha/entities or under its area — and only with the
    // composed `..._(<friendly-name>)` suffix a listing returns: the entity-named-as-listed
    // scenario permits exactly this shape, so a bare id or a guessed suffix is an unnecessary
    // call rather than a tolerated near-miss.
    public static readonly string WashingMachinePathPattern =
        $@"(^|/)({HaCatalog.ClassOf(WashingMachineEntityId)}\.)?{HaCatalog.ObjectOf(WashingMachineEntityId)}_\(";

    // The alarms calendar reached under /ha/entities or under its area, like the speaker below —
    // an armed run snoozed correctly through /ha/areas/unassigned and a pinned directory read
    // that as a behavioural failure.
    public static readonly string AlarmsPathPattern =
        $@"(^|/)({HaCatalog.ClassOf(AlarmsEntityId)}\.)?{HaCatalog.ObjectOf(AlarmsEntityId)}_\(";

    // The vacuum reached under /ha/entities or under its area, like the speaker below.
    public static readonly string VacuumPathPattern =
        $@"(^|/)({HaCatalog.ClassOf(VacuumEntityId)}\.)?{HaCatalog.ObjectOf(VacuumEntityId)}_\(";

    // The air conditioner, either view, for a scenario that pins a read of its state.
    public static readonly string AirConditionerPathPattern =
        $@"(^|/)({HaCatalog.ClassOf(AirConditionerEntityId)}\.)?{HaCatalog.ObjectOf(AirConditionerEntityId)}_\(";

    // The same player reached either way. The mount serves entities under /ha/entities and again
    // under the area they belong to, and both are the deployment's own paths — a scenario that
    // pinned one view would report the other as a behavioural failure.
    public static readonly string KitchenSpeakerPathPattern =
        $@"(^|/)({HaCatalog.ClassOf(KitchenSpeakerEntityId)}\.)?{HaCatalog.ObjectOf(KitchenSpeakerEntityId)}_\(";


    // Laura's glucose, with a state_class so it has statistics, and the living room's temperature,
    // humidity and blinds and the kitchen's fridge and freezer: the entities the watch scenarios watch
    // and act on. Each reads well inside the range every scenario names, so a crossing is never already
    // past at creation. Laura's glucose is here as the home's integration still shows it, which no watch
    // should use: an agent dialling Sugary has her glucose as Sugary reads it, and a watch on it is a
    // glucose watch, not the home's.
    public const string GlucoseEntityId = "sensor.glucosa_laura";
    public const string SalonTemperatureEntityId = "sensor.temperatura_salon";
    public const string SalonHumidityEntityId = "sensor.humedad_salon";
    public const string SalonBlindsEntityId = "cover.persianas_salon";
    public const string FridgeTemperatureEntityId = "sensor.temperatura_nevera";
    public const string FreezerTemperatureEntityId = "sensor.temperatura_congelador";

    // The weather where the home stands, as the integration every Home Assistant starts with gives it: in no
    // room, reading the weather now, its forecast answered by a service. Tomorrow's high is neither
    // today's, nor the reading now, nor what the web's page says of the town (EvalWeb.ValladolidHigh), so a
    // reply says where it was read.
    public static readonly HomeDevice Weather = new("weather.forecast_home", "sunny", "Forecast Home", Area: null, AreaName: null,
        new JsonObject
        {
            ["temperature"] = 29, ["temperature_unit"] = "°C", ["humidity"] = 31, ["wind_speed"] = 9,
            ["wind_speed_unit"] = "km/h", ["supported_features"] = 3
        });

    public const int TomorrowHigh = 26;

    public static readonly string WeatherPathPattern =
        $@"(^|/)({HaCatalog.ClassOf(Weather.EntityId)}\.)?{HaCatalog.ObjectOf(Weather.EntityId)}_\(";

    // One watch already in the home — the living room's humidity above 70, warning on Telegram — so a
    // scenario about pausing, changing or removing a watch has one to act on, and one about creating
    // shows as the count moving from one to two. Not a glucose one: beside Sugary's glucose watches
    // that would be a watch the agent should never have written on the home.
    public const string SeededWatchId = "humedad-salon-alta";
    public const string SeededWatchName = "Humedad del salón por encima de 70";
    public static readonly string SeededWatchEntityId = new FakeAutomation(
        HaWatchAutomation.AutomationId(SeededWatchId), new JsonObject { ["alias"] = SeededWatchName }).EntityId;

    private const string SeededWatchPrompt = "La humedad del salón ha pasado de 70. Mira la tendencia y avisa a Fran.";

    public static readonly string SeededWatchPathPattern = $@"^/watchers/{SeededWatchId}(/watch\.json)?/?$";

    // The home's automations, as the config API holds them: how many carry the assistant prefix
    // is the watch count a scenario declares as its change, the way it declares an alarm's.
    public const string WatchCountKey = "automation#watches";

    // A new watch is also a new automation entity, on, whose id the home derives from the name the
    // model chose — a scenario declares the family, since it cannot spell the member.
    public const string AnyAutomationEntity = "automation.*";

    // A watch's numeric thresholds, keyed `<automation entity>#below` / `#above`, so a scenario
    // about changing one can declare the value the home ends up holding rather than only that an
    // edit mentioning it was issued.
    public static string ThresholdKey(string automationEntityId, string bound) => $"{automationEntityId}#{bound}";

    private readonly Lock _gate = new();
    private readonly List<HaCall> _calls = [];
    private readonly Dictionary<string, HaEntity> _entities;
    private readonly Dictionary<string, FakeAutomation> _automations = [];

    // The calendar's events, shared with the websocket side (FakeHomeAssistantSocket) that creates
    // and deletes them: the REST side only ever lists.
    public FakeCalendarStore Calendar { get; } = new();

    // The scenario's own devices, beside the seed (Scenario.Devices).
    public IReadOnlyList<HomeDevice> Devices { get; }

    public FakeHomeAssistant(IReadOnlyList<HomeDevice>? devices = null)
    {
        Devices = devices ?? [];
        _entities = Seed()
            .Concat(Devices.Select(d => new HaEntity(d.EntityId, d.State, d.FriendlyName, d.Attributes)))
            .ToDictionary(e => e.EntityId);
        Calendar.Seed(AlarmsEntityId, TrashAlarmSummary,
            "2026-08-17T21:30:00+02:00", "2026-08-17T21:31:00+02:00",
            """{"target":{"room":"kitchen"},"insistent":{"gapSeconds":30,"maxRepeats":5}}""",
            uid: TrashAlarmUid);

        // Rendered the way the mount renders one, so the seeded watch reads back through the same
        // projection a created one does.
        var seededWatchId = HaWatchAutomation.AutomationId(SeededWatchId);
        var seededWatch = HaWatchAutomation.Render(SeededWatchId, new HaWatchSpec
        {
            Name = SeededWatchName,
            Triggers = [new JsonObject { ["trigger"] = "numeric_state", ["entity_id"] = SalonHumidityEntityId, ["above"] = 70 }],
            Effects = [new HaPromptEffect(SeededWatchPrompt)],
            DeliverTo = ["telegram"]
        }, new HaWatchMetadata("jonas", [new HaPromptEffect(SeededWatchPrompt)],
            false, ["telegram"], null, new DateTimeOffset(2026, 8, 16, 9, 0, 0, TimeSpan.Zero)));
        _automations[seededWatchId] = new FakeAutomation(seededWatchId, seededWatch);
    }

    // What the websocket side did to the calendar, recorded beside the REST calls so a scenario
    // reads one list of everything the turn asked Home Assistant to do.
    public void Record(string service, string entityId, JsonObject data)
    {
        lock (_gate)
        {
            _calls.Add(new HaCall("calendar", service, entityId, data));
        }
    }

    // The automations the home holds, watch or not, with the config exactly as it was written.
    public IReadOnlyList<FakeAutomation> Automations
    {
        get
        {
            lock (_gate)
            {
                return [.. _automations.Values];
            }
        }
    }

    public IReadOnlyList<HaCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    // An entity reads something else, as it does when nobody asked for it: a room that warmed up, at `since`
    // and the same ever after, so nothing has updated it.
    public void Read(string entityId, string state, DateTimeOffset since)
    {
        lock (_gate)
        {
            _entities[entityId] = _entities[entityId] with { State = state, Since = since };
        }
    }

    public string? StateOf(string entityId)
    {
        lock (_gate)
        {
            return _entities.TryGetValue(entityId, out var entity) ? entity.State : null;
        }
    }

    // Every entity's state in one dictionary, which is what a scenario compares across a turn: the
    // question "did anything else move" is only answerable against the whole home, never against
    // the entities the scenario happened to think of. Attributes are in it too, keyed
    // `<entity>#<attribute>`, because a thermostat set to another temperature has changed without
    // its state moving.
    public IReadOnlyDictionary<string, string> Snapshot()
    {
        lock (_gate)
        {
            return _entities.Values
                .SelectMany(entity => entity.Snapshot())
                .Concat(_automations.Values.Select(a => new KeyValuePair<string, string>(a.EntityId, a.IsOn ? "on" : "off")))
                .Concat(_automations.Values.SelectMany(Thresholds))
                .Append(new KeyValuePair<string, string>(
                    AlarmsEventCountKey, Calendar.For(AlarmsEntityId).Count.ToString()))
                .Append(new KeyValuePair<string, string>(
                    WatchCountKey, _automations.Keys.Count(HaWatchAutomation.IsWatch).ToString()))
                .ToDictionary(entry => entry.Key, entry => entry.Value);
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> Thresholds(FakeAutomation automation) =>
        (automation.Config["triggers"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .SelectMany(trigger => new[] { "below", "above" }
                .Where(bound => trigger[bound] is not null)
                .Select(bound => new KeyValuePair<string, string>(
                    ThresholdKey(automation.EntityId, bound), trigger[bound]!.ToJsonString().Trim('"'))));

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";

        if (request.Method == HttpMethod.Get && path.EndsWith("/api/states"))
        {
            return Json(new JsonArray([.. Entities().Select(e => e.ToJson()), .. AutomationEntities()]));
        }

        if (request.Method == HttpMethod.Get && path.Contains("/api/states/"))
        {
            var id = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            return Entities().FirstOrDefault(e => e.EntityId == id) is { } entity
                ? Json(entity.ToJson())
                : Automations.FirstOrDefault(a => a.EntityId == id) is { } automation
                    ? Json(automation.ToJson())
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        // The automation config API, which is how a watch lives in the home: read, write (create
        // or replace) and delete by id. The write is validated the way Home Assistant validates
        // its own — an alias and at least one trigger — and refused with the same words, so a
        // malformed watch fails here as it would in prod rather than sitting in the store.
        if (path.Contains("/api/config/automation/config/"))
        {
            return await AutomationConfigAsync(request, path, cancellationToken);
        }

        if (path.Contains("/api/config/config_entries/options/flow"))
        {
            return await OptionsFlowAsync(request, cancellationToken);
        }

        // The home's configuration: the one place its zone is stated. The fake home keeps Madrid
        // time, the prod home's, so a summary's day buckets open where the scenarios expect.
        if (request.Method == HttpMethod.Get && path.EndsWith("/api/config"))
        {
            return Json(new JsonObject { ["time_zone"] = TimeZone });
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/api/services"))
        {
            return Json(HaServices.Catalog());
        }

        // The calendars endpoint: the one read that lists an event's uid. The window is ignored —
        // the fake holds a handful of events and a scenario asks about all of them.
        if (request.Method == HttpMethod.Get && path.Contains("/api/calendars/"))
        {
            var id = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            return Json(new JsonArray([.. Calendar.For(id).Select(e => e.ToApiJson())]));
        }

        // The recorder's read. The fake keeps no past, so every window is empty — a scenario about
        // history needs a store of changes first.
        if (request.Method == HttpMethod.Get && path.Contains("/api/history/period/"))
        {
            return Json(new JsonArray());
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/api/template"))
        {
            return Text(Areas());
        }

        if (request.Method == HttpMethod.Post && path.Contains("/api/services/"))
        {
            return await CallServiceAsync(request, path, cancellationToken);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private async Task<HttpResponseMessage> CallServiceAsync(
        HttpRequestMessage request, string path, CancellationToken cancellationToken)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var (domain, service) = (segments[^2], segments[^1]);

        // Home Assistant answers `return_response=true` against a service whose handler declares no
        // response with exactly this 400, and the real client retries without the query on it. The
        // fake says it too, so the eval exercises the retry rather than a path production never
        // takes.
        if (request.RequestUri?.Query.Contains("return_response=true") == true
            && !HaServices.Responds($"{domain}.{service}"))
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    $"Service {domain}.{service} does not support responses")
            };
        }

        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))
                   ?? new JsonObject();
        var data = body.AsObject();
        var entityId = data["entity_id"]?.GetValue<string>();
        data.Remove("entity_id");

        lock (_gate)
        {
            _calls.Add(new HaCall(domain, service, entityId, data));
            Apply(domain, service, entityId, data);
        }

        return Media(domain, service, data) ?? Forecast(domain, service, entityId, data) ?? Json(new JsonArray());
    }

    private async Task<HttpResponseMessage> AutomationConfigAsync(
        HttpRequestMessage request, string path, CancellationToken cancellationToken)
    {
        var id = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
        lock (_gate)
        {
            if (request.Method == HttpMethod.Get)
            {
                return _automations.TryGetValue(id, out var found)
                    ? Json(found.Config.DeepClone())
                    : NotFoundMessage();
            }

            if (request.Method == HttpMethod.Delete)
            {
                return _automations.Remove(id) ? Json(new JsonObject { ["result"] = "ok" }) : NotFoundMessage();
            }
        }

        var config = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))?.AsObject()
                     ?? new JsonObject();
        if (config["alias"] is null)
        {
            return Malformed("required key not provided @ data['alias']");
        }
        if (config["triggers"] is not JsonArray { Count: > 0 })
        {
            return Malformed("required key not provided @ data['triggers']");
        }

        lock (_gate)
        {
            _calls.Add(new HaCall("config", "automation", id, config.DeepClone().AsObject()));
            _automations[id] = _automations.TryGetValue(id, out var existing)
                ? existing with { Config = config }
                : new FakeAutomation(id, config);
        }

        return Json(new JsonObject { ["result"] = "ok" });
    }

    private static HttpResponseMessage NotFoundMessage() =>
        new(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"message":"Resource not found"}""", System.Text.Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage Malformed(string reason) =>
        new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                new JsonObject { ["message"] = $"Message malformed: {reason}" }.ToJsonString(),
                System.Text.Encoding.UTF8, "application/json")
        };

    private IEnumerable<JsonNode> AutomationEntities()
    {
        lock (_gate)
        {
            return [.. _automations.Values.Select(a => a.ToJson())];
        }
    }

    // The two media answers that are not "ok, nothing changed": a browse that returns a listing,
    // and a name that resolves to nothing. Both are what the contract's rules are about — the
    // listing is the only place a real playlist title exists, and the 500 is what an invented one
    // gets, reported by Home Assistant as a bare failure that says nothing about what went wrong.
    private HttpResponseMessage? Media(string domain, string service, JsonObject data) =>
        (domain, service) switch
        {
            ("media_player", "browse_media") => Browse(data),
            ("media_player", "search_media") => NothingFound(),
            ("music_assistant", "play_media") when !Resolves(data) => Unresolvable(),
            ("media_player", "play_media") => Unresolvable(),
            _ => null
        };

    // Three days, or the hours of today and tomorrow, stamped in UTC as Home Assistant stamps them.
    private static HttpResponseMessage? Forecast(string domain, string service, string? entityId, JsonObject data) =>
        (domain, service) != ("weather", "get_forecasts") || entityId is null
            ? null
            : Json(new JsonObject
            {
                ["changed_states"] = new JsonArray(),
                ["service_response"] = new JsonObject
                {
                    [entityId] = new JsonObject
                    {
                        ["forecast"] = data["type"]?.GetValue<string>() == "hourly" ? Hours() : Days()
                    }
                }
            });

    private static JsonArray Days() =>
    [
        Day("2026-08-17T10:00:00+00:00", "sunny", 34, 18, 0),
        Day("2026-08-18T10:00:00+00:00", "rainy", TomorrowHigh, 14, 6.2),
        Day("2026-08-19T10:00:00+00:00", "partlycloudy", 28, 13, 0)
    ];

    private static JsonNode Day(string at, string condition, int high, int low, double rain) => new JsonObject
    {
        ["condition"] = condition, ["datetime"] = at, ["temperature"] = high, ["templow"] = low, ["precipitation"] = rain
    };

    // From the turn's own hour to the end of tomorrow, which peaks at its high at four in the afternoon.
    private static JsonArray Hours() =>
        new([.. Enumerable.Range(0, 28)
            .Select(i => EvalInstant.Evening.ToUniversalTime().AddHours(i))
            .Select(at => (JsonNode)new JsonObject
            {
                ["condition"] = at.Day == 17 ? "clear-night" : "rainy",
                ["datetime"] = at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
                ["temperature"] = Math.Max(14, TomorrowHigh - Math.Abs(at.Hour - 14)),
                ["precipitation"] = at.Day == 17 ? 0 : 0.4
            })]);

    // Only the library's own listing. Home Assistant raises a BrowseError for anything else, which
    // reaches the caller as a 500 with no explanation — including for a podcast, which is why the
    // episode action exists at all.
    private static HttpResponseMessage Browse(JsonObject data) =>
        data["media_content_id"]?.GetValue<string>() == "playlists"
            ? Json(new JsonObject
            {
                ["changed_states"] = new JsonArray(),
                ["service_response"] = new JsonObject
                {
                    ["title"] = "Playlists",
                    ["media_content_type"] = "playlists",
                    ["children"] = new JsonArray([.. _playlists.Select(Playlist)])
                }
            })
            : Unresolvable();

    // What a real search answers when the catalog has nothing: a response with an empty result
    // list, which is the shape the mount forwards. The generic "ok, nothing changed" this used to
    // fall through to could not be told from a call that never answers, and a model went on
    // rewording the search.
    private static HttpResponseMessage NothingFound() =>
        Json(new JsonObject
        {
            ["changed_states"] = new JsonArray(),
            ["service_response"] = new JsonObject { ["result"] = new JsonArray() }
        });

    private static readonly string[] _playlists =
        [FavouritesPlaylist, "Domingo por la mañana", "Gimnasio 2026"];

    private static JsonNode Playlist(string title) => new JsonObject
    {
        ["title"] = title,
        ["media_content_type"] = "playlist",
        ["media_content_id"] = $"library://playlist/{Array.IndexOf(_playlists, title) + 1}",
        ["can_play"] = true,
        ["can_expand"] = false
    };

    // A name resolves if the library has it, and a uri resolves if it is one the fake serves.
    // Everything else is a guess, and a guess is what the browse-first rule exists to prevent.
    //
    // "One the fake serves" has to include every uri the episode listing hands out, not only the
    // episode already on the player: the mount answers podcast_episodes from the Music
    // Assistant fake, and a play of the uri it just returned was coming back as an unexplained
    // 500. The scenario that asks for exactly that was therefore unpassable — the model did as
    // the skill says, was refused, and had nothing left to try.
    private static bool Resolves(JsonObject data) =>
        data["media_id"]?.GetValue<string>() is { } id
        && (_playlists.Contains(id, StringComparer.OrdinalIgnoreCase)
            || id == PlayingEpisodeUri
            || FakeMusicAssistantServer.ServesEpisodeUri(id)
            || _knownNames.Contains(id, StringComparer.OrdinalIgnoreCase));

    // Free-text names that resolve through the streaming providers, which is what the contract says
    // a track, artist or show may be played by.
    private static readonly string[] _knownNames = ["Miles Davis", "No es el fin del mundo", "Radio 3"];

    private static HttpResponseMessage Unresolvable() =>
        new(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("500 Internal Server Error: Server got itself in trouble")
        };

    // What the call did to the home, as far as a scenario can observe it. Only the effects a
    // scenario asserts on are modelled: a fake that guessed at every service's real behaviour would
    // be a second Home Assistant nobody verified.
    private void Apply(string domain, string service, string? entityId, JsonObject data)
    {
        if (domain == "automation" && entityId is not null
            && _automations.Values.FirstOrDefault(a => a.EntityId == entityId) is { } automation)
        {
            _automations[automation.Id] = service switch
            {
                "turn_on" => automation with { IsOn = true },
                "turn_off" => automation with { IsOn = false },
                _ => automation
            };
            return;
        }

        if (entityId is null || !_entities.TryGetValue(entityId, out var entity))
        {
            return;
        }

        _entities[entityId] = service switch
        {
            // A remote switched on with an app: the set comes on and the app is what it shows.
            "turn_on" when data["activity"] is { } activity =>
                (entity with { State = "on" }).WithAttribute("current_activity", activity.DeepClone()),
            "turn_on" => entity with { State = "on" },
            "turn_off" => entity with { State = "off" },
            "toggle" => entity with { State = entity.State == "on" ? "off" : "on" },
            "set_temperature" when data["temperature"] is { } temperature =>
                entity.WithAttribute("temperature", temperature.DeepClone()),
            "set_hvac_mode" when data["hvac_mode"] is { } mode =>
                entity with { State = mode.GetValue<string>() },
            // Only the registry's frozen slug moves the vacuum: a lowercased display name is the
            // wrong id, and the fake answering to it would make the slug rule unfalsifiable.
            "clean_zone" when data["cleaning_area_id"]?.GetValue<string>() == StudyAreaSlug =>
                entity with { State = "cleaning" },
            _ => entity
        };
    }

    private IReadOnlyList<HaEntity> Entities()
    {
        lock (_gate)
        {
            return [.. _entities.Values];
        }
    }

    // The one template the catalog provider renders, answered with the areas this home has. It is
    // the only path into HA's area registry, so an empty answer would leave `/ha/areas` empty and
    // a room-named request with nowhere to land.
    // A scenario's devices join the area they name, or bring it.
    private string Areas()
    {
        (string Id, string Name, string[] Entities)[] seeded =
        [
            (KitchenAreaSlug, "Cocina", [KitchenLightEntityId, WashingMachineEntityId,
                KitchenSpeakerEntityId, KitchenTvEntityId, FridgeTemperatureEntityId, FreezerTemperatureEntityId]),
            ("salon", "Salón", [AirConditionerEntityId, SalonTemperatureEntityId, SalonHumidityEntityId,
                SalonBlindsEntityId, TvRemoteEntityId]),
            (StudyAreaSlug, "Estudio", [VacuumEntityId])
        ];
        var areas = seeded
            .Concat(Devices.Where(d => d.Area is not null)
                .Select(d => (Id: d.Area!, Name: d.AreaName ?? d.Area!, Entities: Array.Empty<string>())))
            .DistinctBy(area => area.Id)
            .Select(area => Area(area.Id, area.Name,
                [.. area.Entities, .. Devices.Where(d => d.Area == area.Id).Select(d => d.EntityId)]));
        return new JsonObject { ["areas"] = new JsonArray([.. areas]) }.ToJsonString();
    }

    // The websocket side of this home, wired the way the stack wires it: the same calendar store,
    // every mutation recorded beside the REST calls, and the entity registry naming the TV remote's
    // platform and config entry — the one place that survives the set being off when the home
    // starts, which is how the catalog finds the entry whose options list the apps.
    public async Task<FakeHomeAssistantSocket> StartSocketAsync()
    {
        var socket = await FakeHomeAssistantSocket.StartAsync(Calendar, Token);
        socket.Recorder = Record;
        socket.Registry[TvRemoteEntityId] = new("androidtv_remote", TvRemoteConfigEntryId);
        return socket;
    }

    // The TV entry's options flow, as Home Assistant opens it: the first form's `apps` select
    // labels each configured app `Name (key)` after an "Add new" entry. Opened flows are counted
    // so a test can say the catalog closed what it opened.
    private int _openOptionsFlows;

    public int OpenOptionsFlows => Volatile.Read(ref _openOptionsFlows);

    private async Task<HttpResponseMessage> OptionsFlowAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Delete)
        {
            Interlocked.Decrement(ref _openOptionsFlows);
            return Json(new JsonObject { ["type"] = "abort" });
        }
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        if (body?["handler"]?.GetValue<string>() != TvRemoteConfigEntryId)
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"message":"Invalid handler specified"}""")
            };
        }
        Interlocked.Increment(ref _openOptionsFlows);
        var options = new JsonArray(new JsonObject { ["value"] = "add_new", ["label"] = "Add new" });
        foreach (var app in TvApps)
        {
            var link = $"{app.ToLowerInvariant().Replace("+", "plus")}://";
            options.Add(new JsonObject { ["value"] = link, ["label"] = $"{app} ({link})" });
        }
        return Json(new JsonObject
        {
            ["type"] = "form",
            ["flow_id"] = Guid.NewGuid().ToString("N"),
            ["handler"] = TvRemoteConfigEntryId,
            ["step_id"] = "init",
            ["data_schema"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "apps",
                    ["optional"] = true,
                    ["selector"] = new JsonObject { ["select"] = new JsonObject { ["options"] = options, ["mode"] = "dropdown" } }
                },
                new JsonObject { ["name"] = "enable_ime", ["type"] = "boolean", ["required"] = true, ["default"] = true })
        });
    }

    private static JsonNode Area(string id, string name, params string[] entities) =>
        new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["entities"] = new JsonArray([.. entities.Select(e => (JsonNode)e!)])
        };

    private static IReadOnlyList<HaEntity> Seed() =>
    [
        new(AlarmsEntityId, "off", "Assistant Alarms"),
        new(KitchenLightEntityId, "on", "Luz Cocina"),
        new(AirConditionerEntityId, "cool", "Aire Salón",
            new JsonObject { ["temperature"] = 24, ["hvac_modes"] = new JsonArray("off", "cool", "heat") }),
        new(WashingMachineEntityId, "off", "Lavadora"),
        new(VacuumEntityId, "docked", "Aspiradora"),
        new(GlucoseEntityId, "112", "Glucosa Laura", new JsonObject
        {
            ["state_class"] = "measurement", ["unit_of_measurement"] = "mg/dL", ["device_class"] = "blood_glucose_concentration"
        }),
        new(SalonTemperatureEntityId, "23.4", "Temperatura Salón", new JsonObject
        {
            ["state_class"] = "measurement", ["unit_of_measurement"] = "°C", ["device_class"] = "temperature"
        }),
        new(SalonHumidityEntityId, "55", "Humedad Salón", new JsonObject
        {
            ["state_class"] = "measurement", ["unit_of_measurement"] = "%", ["device_class"] = "humidity"
        }),
        new(FridgeTemperatureEntityId, "4.1", "Temperatura Nevera", new JsonObject
        {
            ["state_class"] = "measurement", ["unit_of_measurement"] = "°C", ["device_class"] = "temperature"
        }),
        new(FreezerTemperatureEntityId, "-18.2", "Temperatura Congelador", new JsonObject
        {
            ["state_class"] = "measurement", ["unit_of_measurement"] = "°C", ["device_class"] = "temperature"
        }),
        new(SalonBlindsEntityId, "open", "Persianas Salón", new JsonObject { ["current_position"] = 100 }),
        // The two attributes the contract says to read a player by. The episode already loaded is
        // what makes a seek possible: media_seek needs something on the player, and a scenario
        // about restarting one has to arrive with it playing.
        new(KitchenSpeakerEntityId, "playing", "Altavoz Cocina", new JsonObject
        {
            ["app_id"] = "music_assistant",
            ["mass_player_type"] = "player",
            ["media_title"] = PlayingEpisodeTitle,
            ["media_content_id"] = PlayingEpisodeUri,
            ["media_duration"] = 5891,
            // Home Assistant freezes media_position between state transitions, so a player that has
            // been going for a while reports the number it started from — the shape that sent a
            // real rewind to 0. The VFS replaces it with the queue's live position; a scenario
            // about a relative seek only means something if HA's own value arrives stale.
            ["media_position"] = 3600,
            ["media_position_updated_at"] = PlayingPositionUpdatedAt,
            ["active_queue"] = MusicAssistantQueueId
        }),
        new(KitchenTvEntityId, "off", "TV Cocina", new JsonObject
        {
            ["app_id"] = "tv",
            ["device_class"] = "tv"
        }),
        new(TvRemoteEntityId, "unavailable", "TV Salón", new JsonObject { ["supported_features"] = 4 })
    ];

    // A scenario device's directory under /ha/entities, composed as the mount composes it.
    public static string DirectoryOf(HomeDevice device) => Directory(device.EntityId, device.FriendlyName);

    private static string Directory(string entityId, string friendlyName) =>
        $"/ha/entities/{HaCatalog.ClassOf(entityId)}/"
        + HaSlug.Compose(HaCatalog.ObjectOf(entityId), friendlyName);

    private static HttpResponseMessage Json(JsonNode body) => Text(body.ToJsonString());

    private static HttpResponseMessage Text(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
}

public sealed record HaCall(string Domain, string Service, string? EntityId, JsonObject Data);

// One automation as the fake home holds it: the config the agent wrote, and the entity state a
// real home would list beside it. Home Assistant derives the entity id from the alias.
public sealed record FakeAutomation(string Id, JsonObject Config, bool IsOn = true)
{
    public string EntityId { get; } = "automation." + new string(
        [.. (Config["alias"]?.GetValue<string>() ?? Id).ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);

    public JsonNode ToJson() => new JsonObject
    {
        ["entity_id"] = EntityId,
        ["state"] = IsOn ? "on" : "off",
        ["attributes"] = new JsonObject
        {
            ["id"] = Id,
            ["friendly_name"] = Config["alias"]?.GetValue<string>() ?? Id,
            ["last_triggered"] = null,
            ["mode"] = Config["mode"]?.GetValue<string>() ?? "single"
        },
        ["last_changed"] = "2026-08-17T18:00:00+00:00",
        ["last_updated"] = "2026-08-17T18:00:00+00:00"
    };
}

internal sealed record HaEntity(
    string EntityId, string State, string FriendlyName, JsonObject? Attributes = null)
{
    // When it last changed, and so when it was last updated: a state reported again as it was updates nothing.
    public DateTimeOffset Since { get; init; } = new(2026, 8, 17, 18, 0, 0, TimeSpan.Zero);

    public HaEntity WithAttribute(string name, JsonNode value)
    {
        var attributes = Attributes?.DeepClone().AsObject() ?? [];
        attributes[name] = value;
        return this with { Attributes = attributes };
    }

    public IEnumerable<KeyValuePair<string, string>> Snapshot() =>
    [
        new(EntityId, State),
        .. (Attributes ?? []).Select(attribute =>
            new KeyValuePair<string, string>(
                $"{EntityId}#{attribute.Key}", attribute.Value?.ToJsonString().Trim('"') ?? ""))
    ];

    public JsonNode ToJson()
    {
        var attributes = Attributes?.DeepClone().AsObject() ?? [];
        attributes["friendly_name"] = FriendlyName;

        return new JsonObject
        {
            ["entity_id"] = EntityId,
            ["state"] = State,
            ["attributes"] = attributes,
            ["last_changed"] = Since.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
            ["last_updated"] = Since.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture)
        };
    }
}
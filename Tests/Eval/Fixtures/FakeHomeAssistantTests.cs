using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Exceptions;
using Domain.Tools.HomeAssistant.Vfs;
using Domain.Tools.Watches;
using Infrastructure.Clients.HomeAssistant;
using Infrastructure.Clients.MusicAssistant;
using McpServerHomeAssistant.Modules;
using Shouldly;
using Tests.Eval.Harness;
using Tests.Integration.Fixtures;
using Tests.Unit.Domain.HomeAssistant.Vfs;

namespace Tests.Eval.Fixtures;

// The Home Assistant fake, proven against the real client and the real mount. Nothing here needs a
// model: what is being checked is that a scenario running against this fake is running against the
// same surface a deployment serves — the same action files, the same argument parsing, the same
// service call — so that a failure in the eval means the agent got it wrong rather than the fake.
public class FakeHomeAssistantTests
{
    // The living-room TV as the prod one arrives: a remote that is `unavailable` while the set is
    // off and serves no app list, the apps living in its entry's options. Its index line has to
    // carry the apps and the action that takes them, read through the options flow and leaving no
    // flow open, and the launch has to land as the app the fake reports current — the fact a
    // scenario about the line declares as its change.
    [Fact]
    public async Task TheTvRemote_SaysItsAppsOnItsIndexLine_AndALaunchBecomesTheCurrentActivity()
    {
        var home = new FakeHomeAssistant();
        await using var socket = await Socket(home);
        var mount = Mount(home, socket: socket);

        var index = (await mount.ReadAsync(Relative("/ha/" + HaVfsPath.SetupIndexFileName), null, null, CancellationToken.None))
            .ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content;
        var line = index.Split('\n').Single(l => l.Contains(HaCatalog.ObjectOf(FakeHomeAssistant.TvRemoteEntityId) + "_("));
        line.ShouldContain("./turn_on --activity: ");
        line.ShouldContain("Crunchyroll");
        line.ShouldContain("Plex");
        home.OpenOptionsFlows.ShouldBe(0);

        var result = await mount.ExecAsync(
            Relative(FakeHomeAssistant.TvRemoteDirectory), "./turn_on --activity Crunchyroll", timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0, exec.Stderr);
        JsonNode.Parse(exec.Stdout)!["changed"]!.AsArray().Count.ShouldBe(0);
        home.Snapshot()[FakeHomeAssistant.TvRemoteEntityId].ShouldBe("on");
        home.Snapshot()[FakeHomeAssistant.TvRemoteActivityKey].ShouldBe("Crunchyroll");
    }

    [Fact]
    public async Task TheAlarmsCalendar_OffersCreateListAndDelete_AsActionFiles()
    {
        var files = await Mount().GlobAsync(Relative("/ha/entities/calendar"), "**", CancellationToken.None);

        var directory = Relative(FakeHomeAssistant.AlarmsDirectory);
        Paths(files).ShouldContain(directory + "/create_event");
        Paths(files).ShouldContain(directory + "/get_events");
        Paths(files).ShouldContain(directory + "/delete_event");
        Paths(files).ShouldNotContain(directory + "/update_event");
    }

    // The recorder's reads are served in the deployment whether or not Music Assistant is, so the
    // fake mount serves them too: a scenario that asks about the past finds ./history and gets the
    // fake's honest empty window, not a missing file.
    [Fact]
    public async Task EveryEntityDirectory_ServesHistory_AsTheDeploymentDoes()
    {
        var home = new FakeHomeAssistant();
        var files = await Mount(home).GlobAsync(Relative("/ha/entities/calendar"), "**", CancellationToken.None);
        Paths(files).ShouldContain(Relative(FakeHomeAssistant.AlarmsDirectory) + "/history");

        var result = await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.AlarmsDirectory), "./history", timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0, exec.Stderr);
        JsonNode.Parse(exec.Stdout)!["count"]!.GetValue<int>().ShouldBe(0);
    }

    [Fact]
    public async Task TheAlarmsCalendar_IsServedUnderItsAreaToo_AndThePatternAcceptsBothViews()
    {
        // The mount serves the calendar again under its area (unassigned — it belongs to none),
        // and both are the deployment's own paths: the snooze scenario pinned the entities view
        // and an armed run that wrote the correct event through the area view went red on it.
        var files = await Mount().GlobAsync(Relative("/ha/areas"), "**", CancellationToken.None);
        var areaView = Paths(files).Single(p => p.EndsWith("/create_event"));
        var areaDirectory = "/ha/" + areaView[..areaView.LastIndexOf('/')];

        Regex.IsMatch(areaDirectory, FakeHomeAssistant.AlarmsPathPattern, RegexOptions.IgnoreCase)
            .ShouldBeTrue(areaDirectory);
        Regex.IsMatch(
                FakeHomeAssistant.AlarmsDirectory, FakeHomeAssistant.AlarmsPathPattern,
                RegexOptions.IgnoreCase)
            .ShouldBeTrue(FakeHomeAssistant.AlarmsDirectory);
    }

    [Fact]
    public async Task CreatingAnEvent_ReachesTheCalendar_WithTheArgumentsTheAgentWrote()
    {
        var home = new FakeHomeAssistant();
        await using var socket = await Socket(home);

        var result = await Mount(home, socket: socket).ExecAsync(
            Relative(FakeHomeAssistant.AlarmsDirectory),
            """./create_event --summary "Levántate" --start_date_time "2026-08-18 07:00:00" """,
            timeoutSeconds: null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        var call = home.Calls.ShouldHaveSingleItem();
        call.Domain.ShouldBe("calendar");
        call.Service.ShouldBe("create_event");
        call.EntityId.ShouldBe(FakeHomeAssistant.AlarmsEntityId);
        call.Data["summary"]!.GetValue<string>().ShouldBe("Levántate");
        call.Data["dtstart"]!.GetValue<string>().ShouldBe("2026-08-18 07:00:00");
        home.Snapshot()[FakeHomeAssistant.AlarmsEventCountKey].ShouldBe("2");
    }

    // The seeded alarm is listed with the uid the cancel scenario expects back — a uid is only
    // knowable from this listing, which is what makes "list, then delete" falsifiable.
    [Fact]
    public async Task ListingTheCalendar_ReturnsTheSeededAlarm_WithItsUid()
    {
        var home = new FakeHomeAssistant();

        var result = await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.AlarmsDirectory), "./get_events --days 30",
            timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0, exec.Stderr);
        var alarm = JsonNode.Parse(exec.Stdout)!["events"]!.AsArray().ShouldHaveSingleItem()!;
        alarm["uid"]!.GetValue<string>().ShouldBe(FakeHomeAssistant.TrashAlarmUid);
        alarm["summary"]!.GetValue<string>().ShouldBe(FakeHomeAssistant.TrashAlarmSummary);
        home.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task DeletingByUid_RemovesTheAlarm_AndTheSnapshotShowsIt()
    {
        var home = new FakeHomeAssistant();
        await using var socket = await Socket(home);

        var result = await Mount(home, socket: socket).ExecAsync(
            Relative(FakeHomeAssistant.AlarmsDirectory),
            $"./delete_event --uid {FakeHomeAssistant.TrashAlarmUid}",
            timeoutSeconds: null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        var call = home.Calls.ShouldHaveSingleItem();
        call.Service.ShouldBe("delete_event");
        call.Data["uid"]!.GetValue<string>().ShouldBe(FakeHomeAssistant.TrashAlarmUid);
        home.Snapshot()[FakeHomeAssistant.AlarmsEventCountKey].ShouldBe("0");
    }

    [Fact]
    public async Task AnActionThatChangesADevice_MovesTheStateTheFakeReports()
    {
        var home = new FakeHomeAssistant();

        await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.KitchenLightDirectory), "./turn_off",
            timeoutSeconds: null, CancellationToken.None);

        home.StateOf(FakeHomeAssistant.KitchenLightEntityId).ShouldBe("off");
    }

    [Fact]
    public async Task SettingATargetTemperature_ShowsUpInTheSnapshot_ThoughTheStateDidNotMove()
    {
        // A thermostat moved to another temperature has changed without its state changing, so a
        // snapshot that only carried states would report "nothing happened" for the one call the
        // user actually made.
        var home = new FakeHomeAssistant();

        await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.AirConditionerDirectory), "./set_temperature --temperature 22",
            timeoutSeconds: null, CancellationToken.None);

        var snapshot = home.Snapshot();
        snapshot[FakeHomeAssistant.AirConditionerEntityId].ShouldBe("cool");
        snapshot[FakeHomeAssistant.AirConditionerEntityId + "#temperature"].ShouldBe("22");
    }

    // A scenario that needs more of a home than the seed adds its own devices: one in a room the
    // home already has, one in a room it brings, and both read like any seeded device.
    [Fact]
    public async Task AScenariosDevices_JoinTheHome_InTheirRooms_AndReadTheirState()
    {
        var home = new FakeHomeAssistant(
        [
            new HomeDevice("climate.estudio", "off", "Aire Estudio", FakeHomeAssistant.StudyAreaSlug, "Estudio"),
            new HomeDevice("climate.dormitorio", "heat", "Aire Dormitorio", "dormitorio", "Dormitorio",
                new JsonObject { ["temperature"] = 21 })
        ]);
        var mount = Mount(home);

        var areas = Paths(await mount.GlobAsync(Relative("/ha/areas"), "**", CancellationToken.None));
        areas.ShouldContain(p => p.Contains("dormitorio") && p.Contains(HaCatalog.ObjectOf("climate.dormitorio") + "_("));
        areas.ShouldContain(p => p.Contains(FakeHomeAssistant.StudyAreaSlug) && p.Contains(HaCatalog.ObjectOf("climate.estudio") + "_("));
        areas.ShouldContain(p => p.Contains(HaCatalog.ObjectOf(FakeHomeAssistant.VacuumEntityId) + "_("));

        var state = await mount.ReadAsync(
            Relative(FakeHomeAssistant.DirectoryOf(home.Devices[1])) + "/state.json", offset: null, limit: null,
            CancellationToken.None);
        state.ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content.ShouldContain("\"heat\"");
        home.Snapshot()["climate.estudio"].ShouldBe("off");
    }

    [Theory]
    [InlineData("daily", "2026-08-18T12:00:00", 3)]
    [InlineData("hourly", "2026-08-18T16:00:00", 28)]
    public async Task TheHomesForecast_SaysTomorrowsHigh_OnTheHomesClock(string type, string at, int entries)
    {
        var home = new FakeHomeAssistant([FakeHomeAssistant.Weather]);

        var result = await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.DirectoryOf(FakeHomeAssistant.Weather)), $"./get_forecasts --type {type}",
            timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0, exec.Stderr);
        var forecast = JsonNode.Parse(exec.Stdout)!["response"]![FakeHomeAssistant.Weather.EntityId]!["forecast"]!.AsArray();
        forecast.Count.ShouldBe(entries);
        forecast.Single(entry => entry!["datetime"]!.GetValue<string>().StartsWith(at))!["temperature"]!.GetValue<int>()
            .ShouldBe(FakeHomeAssistant.TomorrowHigh);
    }

    [Fact]
    public async Task ReadingAnEntity_ReturnsTheLiveState()
    {
        var home = new FakeHomeAssistant();

        var read = await Mount(home).ReadAsync(
            Relative(FakeHomeAssistant.KitchenLightDirectory) + "/state.json", offset: null, limit: null,
            CancellationToken.None);

        read.ShouldBeOfType<FsResult<FsReadResult>.Ok>().Value.Content.ShouldContain("\"on\"");
    }

    [Fact]
    public async Task ATurnThatOnlyRead_LeavesNothingForTheDiffToReport()
    {
        // The other half of the state diff's contract: a read is not a change. Taken around real
        // calls through the real mount rather than around two dictionaries somebody typed, because
        // what is being checked is that reading through this fake has no side effects.
        var home = new FakeHomeAssistant();
        var mount = Mount(home);
        var before = home.Snapshot();

        await mount.ReadAsync(Relative(FakeHomeAssistant.KitchenLightDirectory) + "/state.json",
            offset: null, limit: null, CancellationToken.None);
        await mount.GlobAsync(Relative("/ha/entities"), "**", CancellationToken.None);
        await mount.ExecAsync(Relative(FakeHomeAssistant.KitchenLightDirectory), "./turn_off --help",
            timeoutSeconds: null, CancellationToken.None);

        home.Snapshot().ShouldBe(before);
        home.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task BrowsingTheLibrary_ReturnsTheTitlesTheUserActuallyHas()
    {
        // The whole point of the browse-before-you-play rule: what the user calls the list and
        // what the list is called are different strings, and only this call knows the second one.
        var home = new FakeHomeAssistant();

        var result = await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.KitchenSpeakerDirectory),
            "./browse_media --media_content_id playlists --media_content_type music_assistant",
            timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0);
        exec.Stdout.ShouldContain(FakeHomeAssistant.FavouritesPlaylist);
    }

    [Fact]
    public async Task SearchingTheCatalogForNothing_AnswersWithAnEmptyResultList()
    {
        // A real search_media returns a response: {"result": [...]}. A fake that answered the
        // generic "ok, nothing changed" left a model unable to tell "no results" from "this call
        // does not answer", and it went on rewording the search.
        var home = new FakeHomeAssistant();

        var result = await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.KitchenSpeakerDirectory),
            """./search_media --search_query "Radio Faro del Sur" """,
            timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0);
        exec.Stdout.ShouldContain("\"result\":[]");
    }

    [Fact]
    public async Task PlayingAPlaylistTheLibraryDoesNotHave_FailsTheWayHomeAssistantFails()
    {
        // A 500 with nothing useful in it, which is exactly what a real home answers when
        // play_media cannot resolve a name. A fake that accepted an invented title would make the
        // browse-first rule unfalsifiable.
        var home = new FakeHomeAssistant();

        var result = await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.KitchenSpeakerDirectory),
            """./music_assistant.play_media --media_id "Mi música favorita" --media_type playlist""",
            timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(1);
        exec.Stderr.ShouldContain("./browse_media");
    }

    [Fact]
    public async Task PlayingAPlaylistThatIsInTheLibrary_ReachesMusicAssistant()
    {
        var home = new FakeHomeAssistant();

        var result = await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.KitchenSpeakerDirectory),
            $"""./music_assistant.play_media --media_id "{FakeHomeAssistant.FavouritesPlaylist}" --media_type playlist""",
            timeoutSeconds: null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        var call = home.Calls.ShouldHaveSingleItem();
        call.Domain.ShouldBe("music_assistant");
        call.Service.ShouldBe("play_media");
        call.EntityId.ShouldBe(FakeHomeAssistant.KitchenSpeakerEntityId);
        call.Data["media_id"]!.GetValue<string>().ShouldBe(FakeHomeAssistant.FavouritesPlaylist);
    }

    [Fact]
    public async Task ListingAPodcastsEpisodes_ReturnsTheUriEachOnePlaysBy()
    {
        // The action Home Assistant has no service for. It is served by the mount against Music
        // Assistant's own websocket, so an eval that skipped this fake would leave the one rule
        // about episodes untestable.
        await using var music = await FakeMusicAssistantServer.StartAsync();
        var home = new FakeHomeAssistant();

        var result = await Mount(home, music).ExecAsync(
            Relative(FakeHomeAssistant.KitchenSpeakerDirectory),
            """./music_assistant.podcast_episodes --podcast "No es el fin del mundo" --match "Palantir" """,
            timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0);
        exec.Stdout.ShouldContain("podcast_episode/4Fk1sWv0xKvJ6teiCpTAJN");
    }

    // The other half of the same contract, and the half nobody had written: the uri the listing
    // hands out has to be one the fake will then play. It was not — Resolves accepted only the
    // episode already on the player (5V4Bf), so the Palantir uri the listing returns (4Fk…) came
    // back as an unexplained 500. The scenario built on this was unpassable, and glm-5.3-flash
    // failed it four runs a night for doing exactly what the skill asks.
    [Fact]
    public async Task PlayingTheUriThatListingGave_Resolves()
    {
        await using var music = await FakeMusicAssistantServer.StartAsync();
        var home = new FakeHomeAssistant();

        var result = await Mount(home, music).ExecAsync(
            Relative(FakeHomeAssistant.KitchenSpeakerDirectory),
            """./music_assistant.play_media --media_id "spotify--w2nq2jMe://podcast_episode/4Fk1sWv0xKvJ6teiCpTAJN" """,
            timeoutSeconds: null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0);
    }

    [Fact]
    public async Task TheStudy_KeepsItsFrozenSlugUnderItsNewName()
    {
        // The area was created as "Despacho" and later renamed to "Estudio": HA freezes the slug
        // at creation, so the directory keeps the old word and the display name carries the new
        // one. This gap is the whole subject of the area-slug rule.
        var files = await Mount().GlobAsync(Relative("/ha/areas/despacho"), "**", CancellationToken.None);

        Paths(files).ShouldContain(path => path.Contains("aspiradora"));
    }

    [Fact]
    public async Task TheCleanZoneHelp_SaysTheArgumentIsAnAreaSlug()
    {
        var result = await Mount().ExecAsync(
            Relative(FakeHomeAssistant.VacuumDirectory), "./clean_zone --help",
            timeoutSeconds: null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.Stdout
            .ShouldContain("AREA_ID (slug: read it verbatim from the setup index heading");
    }

    [Fact]
    public async Task CleaningAnArea_AnswersToTheSlugAndNotToTheDisplayName()
    {
        var home = new FakeHomeAssistant();

        // The display name, lowercased the way a model derives it, cleans nothing…
        await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.VacuumDirectory), "./clean_zone --cleaning_area_id estudio",
            timeoutSeconds: null, CancellationToken.None);
        home.StateOf(FakeHomeAssistant.VacuumEntityId).ShouldBe("docked");

        // …and the frozen slug from the registry does.
        await Mount(home).ExecAsync(
            Relative(FakeHomeAssistant.VacuumDirectory), "./clean_zone --cleaning_area_id despacho",
            timeoutSeconds: null, CancellationToken.None);
        home.StateOf(FakeHomeAssistant.VacuumEntityId).ShouldBe("cleaning");
    }

    // The automation config API, proven against the real client: a written automation is read
    // back, listed as an entity, and counted in the snapshot as a watch when it carries the
    // assistant prefix; a hand-made one is listed and not counted.
    [Fact]
    public async Task TheAutomationConfigApi_RoundTripsThroughTheRealClient_AndCountsWatches()
    {
        var home = new FakeHomeAssistant();
        var client = Client(home);
        var watch = new JsonObject
        {
            ["alias"] = "Laura's sugar",
            ["mode"] = "single",
            ["triggers"] = new JsonArray(new JsonObject { ["trigger"] = "numeric_state", ["entity_id"] = "sensor.glucose", ["above"] = 180 }),
            ["actions"] = new JsonArray()
        };

        await client.UpsertAutomationConfigAsync(HaWatchAutomation.AutomationId("laura-sugar-high"), watch);
        var bridge = watch.DeepClone().AsObject();
        bridge["alias"] = "Voice alarm bridge";
        await client.UpsertAutomationConfigAsync("voice_alarm_bridge", bridge);

        (await client.GetAutomationConfigAsync(HaWatchAutomation.AutomationId("laura-sugar-high")))!["alias"]!
            .GetValue<string>().ShouldBe("Laura's sugar");
        // The home starts with one watch seeded (Laura's sugar below 70), so two written here make three.
        var listed = await client.ListAutomationsAsync();
        listed.Count.ShouldBe(3);
        var written = listed.Single(a => a.ConfigId == HaWatchAutomation.AutomationId("laura-sugar-high"));
        written.IsOn.ShouldBeTrue();
        home.Snapshot()[FakeHomeAssistant.WatchCountKey].ShouldBe("2");

        await client.CallServiceAsync("automation", "turn_off", written.EntityId, null);
        (await client.ListAutomationsAsync()).Single(a => a.EntityId == written.EntityId).IsOn.ShouldBeFalse();
        home.Snapshot()[written.EntityId].ShouldBe("off");

        await client.DeleteAutomationConfigAsync(HaWatchAutomation.AutomationId("laura-sugar-high"));
        home.Snapshot()[FakeHomeAssistant.WatchCountKey].ShouldBe("1");
        (await client.GetAutomationConfigAsync(HaWatchAutomation.AutomationId("laura-sugar-high"))).ShouldBeNull();
    }

    [Fact]
    public async Task TheAutomationConfigApi_RefusesAConfigWithNoTrigger_WithHomeAssistantsWords()
    {
        var ex = await Should.ThrowAsync<HomeAssistantConfigRejectedException>(() =>
            Client(new FakeHomeAssistant()).UpsertAutomationConfigAsync(
                HaWatchAutomation.AutomationId("broken"),
                new JsonObject { ["alias"] = "Broken", ["triggers"] = new JsonArray(), ["actions"] = new JsonArray() }));

        ex.Message.ShouldStartWith("Message malformed:");
    }

    // The hub's rooms and the home's area slugs must never coincide, or a scenario cannot tell an
    // announcement aimed at the hub's room from one aimed at the home's area — the prod mistake.
    [Fact]
    public async Task NoAreaSlug_SpellsAVoiceHubRoom()
    {
        var areas = Paths(await Mount().GlobAsync(Relative("/ha/areas"), "*/", CancellationToken.None))
            .Select(p => p.Trim('/').Split('/').Last())
            .ToList();

        areas.ShouldContain(FakeHomeAssistant.KitchenAreaSlug);
        areas.ShouldNotContain(room => EvalStack.Roster.Any(s => s.Room.Equals(room, StringComparison.OrdinalIgnoreCase)));
    }

    // A threshold edited through the mount moves the watch's threshold key in the snapshot, so a
    // scenario can declare the value the home ends up holding.
    [Fact]
    public async Task EditingAWatchsThreshold_MovesItsThresholdKey_AndNothingElseAboutIt()
    {
        var home = new FakeHomeAssistant();
        var before = home.Snapshot();
        var key = FakeHomeAssistant.ThresholdKey(FakeHomeAssistant.SeededWatchEntityId, "above");
        before[key].ShouldBe("70");

        var result = await WatchMount(home).EditAsync(
            RelativeToWatchers($"/watchers/{FakeHomeAssistant.SeededWatchId}/watch.json"),
            [new Domain.DTOs.TextEdit("\"above\": 70", "\"above\": 65")], CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsEditResult>.Ok>();
        var after = home.Snapshot();
        after[key].ShouldBe("65");
        after[FakeHomeAssistant.WatchCountKey].ShouldBe(before[FakeHomeAssistant.WatchCountKey]);
        after.Where(entry => before.GetValueOrDefault(entry.Key) != entry.Value).Select(entry => entry.Key).ShouldBe([key]);
    }

    private static HomeAssistantClient Client(FakeHomeAssistant home) => new(
        new HttpClient(home) { BaseAddress = new Uri("http://home-assistant.eval") }, FakeHomeAssistant.Token);

    private static Task<FakeHomeAssistantSocket> Socket(FakeHomeAssistant home) => home.StartSocketAsync();

    private static HaFileSystem Mount(
        FakeHomeAssistant? home = null, FakeMusicAssistantServer? music = null, FakeHomeAssistantSocket? socket = null)
    {
        var fake = home ?? new FakeHomeAssistant();
        IHomeAssistantClient client() => new HomeAssistantClient(
            new HttpClient(fake) { BaseAddress = new Uri(socket?.BaseUrl ?? "http://home-assistant.eval") },
            FakeHomeAssistant.Token);

        // The served actions are the deployment's own list, so the podcast action exists only
        // where Music Assistant does and the calendar's and the recorder's are always there.
        IMusicAssistantClient musicClient() =>
            new MusicAssistantClient(music!.BaseUrl, FakeMusicAssistantServer.ValidToken);

        return new HaFileSystem(
            new HaCatalogProvider(client, extraServices: ConfigModule.ServedActions(musicConfigured: music is not null)),
            client,
            musicClientFactory: music is null ? null : musicClient);
    }

    // The home's watches, at /watchers, over the same fake home.
    private static HaWatchFileSystem WatchMount(FakeHomeAssistant home)
    {
        IHomeAssistantClient client() => new HomeAssistantClient(
            new HttpClient(home) { BaseAddress = new Uri("http://home-assistant.eval") }, FakeHomeAssistant.Token);
        return HaWatchMount.Over(client);
    }

    // The backend is handed mount-relative paths; the `/ha` prefix a scenario asserts on is the
    // router's, and it is stripped before the backend ever sees it.
    private static string Relative(string path) => path["/ha/".Length..];

    private static string RelativeToWatchers(string path) => path[(Watchers.MountPoint.Length + 1)..];

    private static IReadOnlyList<string> Paths(FsResult<FsGlobResult> result) =>
        result.ShouldBeOfType<FsResult<FsGlobResult>.Ok>().Value.Entries;
}
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Domain.Exceptions;
using Domain.Tools.HomeAssistant.Vfs;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using static Tests.Unit.Domain.HomeAssistant.Vfs.FakeHaClient;

namespace Tests.Unit.Domain.HomeAssistant.Vfs;

public class HaFileSystemExecTests
{
    private static HaFileSystem Build(out FakeHaClient client)
    {
        client = new FakeHaClient
        {
            States = { Entity("light.kitchen", "off") },
            Services = { Service("light", "turn_on", AnyEntityTarget(),
                ("brightness_pct", new HaServiceField { Selector = JsonNode.Parse("""{"number":{"min":1,"max":100}}""") })) }
        };
        var local = client;
        var provider = new HaCatalogProvider(() => local, new FakeTimeProvider());
        return new HaFileSystem(provider, () => local);
    }

    [Fact]
    public async Task Exec_CallsService_WithParsedData()
    {
        var fs = Build(out var client);
        var result = await fs.ExecAsync("entities/light/kitchen", "./turn_on --brightness_pct 60", null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        client.LastCall!.Value.Domain.ShouldBe("light");
        client.LastCall.Value.Service.ShouldBe("turn_on");
        client.LastCall.Value.EntityId.ShouldBe("light.kitchen");
        client.LastCall.Value.Data!["brightness_pct"]!.GetValue<int>().ShouldBe(60);
    }

    [Fact]
    public async Task Exec_Help_ReturnsUsage_ExitZero_NoCall()
    {
        var fs = Build(out var client);
        var result = await fs.ExecAsync("entities/light/kitchen", "./turn_on --help", null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(0);
        exec.Stdout.ShouldContain("--brightness_pct");
        client.LastCall.ShouldBeNull();
    }

    [Fact]
    public async Task Exec_WhatAnActionChanged_NamesNothingTheHomeHides()
    {
        var client = new FakeHaClient
        {
            States = { Entity("light.kitchen", "off"), Entity("sensor.kitchen_relay", "off") },
            Services = { Service("light", "turn_on", AnyEntityTarget()) },
            AreaTemplateJson =
                """{"areas":[{"id":"kitchen","name":"Kitchen","entities":["light.kitchen","sensor.kitchen_relay"]}],"hidden":["sensor.kitchen_relay"]}""",
            CallHandler = (_, _, _, _) => new HaServiceCallResult
            {
                ChangedEntities = [Entity("light.kitchen", "on"), Entity("sensor.kitchen_relay", "on")]
            }
        };
        var fs = new HaFileSystem(new HaCatalogProvider(() => client, new FakeTimeProvider()), () => client);

        var result = await fs.ExecAsync("entities/light/kitchen", "./turn_on", null, CancellationToken.None);

        var stdout = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.Stdout;
        JsonNode.Parse(stdout)!["changed"]!.AsArray().Select(line => line!.GetValue<string>()).ShouldBe(["light.kitchen → on"]);
    }

    // The skill says every instant the mount shows is on the home's clock, and what a service answered
    // was the one that was not: an hourly forecast read two hours early in summer.
    [Fact]
    public async Task Exec_WhatAServiceAnswers_SaysItsInstantsOnTheHomesClock()
    {
        var client = new FakeHaClient
        {
            States = { Entity("weather.home", "sunny") },
            Services = { Service("weather", "get_forecasts", AnyEntityTarget()) },
            TimeZone = "Europe/Madrid",
            CallHandler = (_, _, _, _) => new HaServiceCallResult
            {
                ChangedEntities = [],
                Response = JsonNode.Parse(
                    """{"weather.home":{"forecast":[{"datetime":"2026-08-18T10:00:00+00:00","temperature":26},{"datetime":"2026-08-18T11:00:00Z","condition":"2026-08-18"}]}}""")
            }
        };
        var fs = new HaFileSystem(new HaCatalogProvider(() => client, new FakeTimeProvider()), () => client);

        var result = await fs.ExecAsync("entities/weather/home", "./get_forecasts", null, CancellationToken.None);

        var stdout = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.Stdout;
        var forecast = JsonNode.Parse(stdout)!["response"]!["weather.home"]!["forecast"]!.AsArray();
        forecast[0]!["datetime"]!.GetValue<string>().ShouldBe("2026-08-18T12:00:00+02:00");
        forecast[0]!["temperature"]!.GetValue<int>().ShouldBe(26);
        forecast[1]!["datetime"]!.GetValue<string>().ShouldBe("2026-08-18T13:00:00+02:00");
        forecast[1]!["condition"]!.GetValue<string>().ShouldBe("2026-08-18");
    }

    // `./turn_on` is the spelling taught, because a real shell needs it once exec runs in the
    // sandbox; the bare name is the one a listing shows. Both run the one action.
    [Theory]
    [InlineData("turn_on")]
    public async Task Exec_WithOrWithoutTheDotSlash_RunsTheAction(string command)
    {
        var fs = Build(out var client);
        var result = await fs.ExecAsync("entities/light/kitchen", command, null, CancellationToken.None);
        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        client.LastCall.ShouldNotBeNull();
    }

    // The actions lost their suffix: the old spelling names nothing, and the refusal lists the
    // names that do, so a model that learned `turn_on.sh` finds `turn_on` in the same answer.
    [Theory]
    [InlineData("./turn_on.sh --brightness_pct 60")]
    public async Task Exec_TheOldScriptName_IsNotFoundAndListsTheActions(string command)
    {
        var fs = Build(out var client);
        var result = await fs.ExecAsync("entities/light/kitchen", command, null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(127);
        exec.Stderr.ShouldContain("command not found: turn_on.sh");
        exec.Stderr.ShouldContain("Available actions: turn_on");
        exec.Stderr.ShouldNotContain("turn_on.sh,");
        client.LastCall.ShouldBeNull();
    }

    [Fact]
    public async Task Exec_BadArg_Returns2()
    {
        var fs = Build(out _);
        var result = await fs.ExecAsync("entities/light/kitchen", "./turn_on --nope 1", null, CancellationToken.None);
        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(2);
        exec.Stderr.ShouldContain("nope");
    }

    [Fact]
    public async Task Exec_NotAnEntityDir_Returns127()
    {
        var fs = Build(out _);
        var result = await fs.ExecAsync("entities/light", "./turn_on", null, CancellationToken.None);
        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(127);
    }

    // The listing gives an action a path of its own, and a call that names it there runs it as from the entity's
    // directory.
    [Fact]
    public async Task Exec_AtTheActionsOwnPath_RunsItAsFromTheEntitysDirectory()
    {
        var fs = Build(out var client);

        var ran = await fs.ExecAsync("entities/light/kitchen/turn_on", "./turn_on --brightness_pct 60", null, CancellationToken.None);

        ran.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        client.LastCall!.Value.EntityId.ShouldBe("light.kitchen");
        client.LastCall.Value.Data!["brightness_pct"]!.GetValue<int>().ShouldBe(60);
    }

    [Theory]
    [InlineData("entities/light/kitchen/open_cover")]
    [InlineData("entities/light/kitchen/state.json")]
    public async Task Exec_AtALeafThatIsNoActionOfTheEntitys_Returns127_AndCallsNothing(string path)
    {
        var fs = Build(out var client);

        var ran = await fs.ExecAsync(path, "./turn_on", null, CancellationToken.None);

        ran.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(127);
        client.LastCall.ShouldBeNull();
    }

    [Fact]
    public async Task Exec_HaFailure_Returns1_WithHint()
    {
        var fs = Build(out var client);
        client.CallHandler = (_, _, _, _) => throw new HomeAssistantException("400 bad field", 400);
        var result = await fs.ExecAsync("entities/light/kitchen", "./turn_on --brightness_pct 60", null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(1);
        exec.Stderr.ShouldContain("400 bad field");
        exec.Stderr.ShouldContain("--help");
    }

    [Fact]
    public async Task Exec_HaServerSideFailure_OnAPlainAction_SaysNotToRetry_AndNothingAboutMedia()
    {
        var fs = Build(out var client);
        client.CallHandler = (_, _, _, _) =>
            throw new HomeAssistantException("Home Assistant returned 500: Server got itself in trouble", 500);
        var result = await fs.ExecAsync("entities/light/kitchen", "./turn_on --brightness_pct 60", null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(1);
        exec.Stderr.ShouldContain("500");
        exec.Stderr.ShouldContain("not retry");
        exec.Stderr.ShouldNotContain("browse_media");
        exec.Stderr.ShouldNotContain("field types");
    }

    // A name that did not resolve: the recovery is one exact listing call, spelled out, not a
    // bare `./browse_media` the model then has to guess arguments for — that bare spelling sent
    // a model to a browse with the wrong content id, which fails with the same 500 and the same
    // advice, round and round.
    [Fact]
    public async Task Exec_PlayMediaFails_NamesTheExactListingCall_AndTheEnd()
    {
        var fs = BuildPlayer(out var client);
        client.CallHandler = (_, _, _, _) =>
            throw new HomeAssistantException("Home Assistant returned 500: Server got itself in trouble", 500);
        var result = await fs.ExecAsync("entities/media_player/kitchen",
            "./music_assistant.play_media --media_id \"Radio Faro del Sur\" --media_type radio", null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(1);
        exec.Stderr.ShouldContain("./browse_media --media_content_id playlists --media_content_type music_assistant");
        exec.Stderr.ShouldContain("say so");
    }

    // The listing itself failing cannot be answered with "list the library": that is the call
    // that just failed. It says which listing works and that nothing else lists the library.
    [Theory]
    [InlineData("./browse_media --media_content_id radio --media_content_type music_assistant")]
    [InlineData("./search_media --search_query \"Radio Faro del Sur\"")]
    public async Task Exec_ListingFails_SaysTheListingFailed_NotToListAgain(string command)
    {
        var fs = BuildPlayer(out var client);
        client.CallHandler = (_, _, _, _) =>
            throw new HomeAssistantException("Home Assistant returned 500: Server got itself in trouble", 500);
        var result = await fs.ExecAsync("entities/media_player/kitchen", command, null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(1);
        exec.Stderr.ShouldContain("listing itself failed");
        exec.Stderr.ShouldContain("./browse_media --media_content_id playlists --media_content_type music_assistant");
        exec.Stderr.ShouldNotContain("a named item may not exist");
    }

    private static HaFileSystem BuildPlayer(out FakeHaClient client)
    {
        client = new FakeHaClient
        {
            States = { Entity("media_player.kitchen", "idle") },
            Services =
            {
                Service("music_assistant", "play_media", DomainTarget("media_player"),
                    ("media_id", new HaServiceField { Required = true }),
                    ("media_type", new HaServiceField())),
                Service("media_player", "browse_media", AnyEntityTarget(),
                    ("media_content_id", new HaServiceField()),
                    ("media_content_type", new HaServiceField())),
                Service("media_player", "search_media", AnyEntityTarget(),
                    ("search_query", new HaServiceField { Required = true }),
                    ("media_content_type", new HaServiceField()))
            }
        };
        var local = client;
        var provider = new HaCatalogProvider(() => local, new FakeTimeProvider());
        return new HaFileSystem(provider, () => local);
    }

    [Fact]
    public async Task Exec_HaFailure_NoStatusCode_Returns1_MessageOnly()
    {
        var fs = Build(out var client);
        client.CallHandler = (_, _, _, _) => throw new HomeAssistantException("boom");
        var result = await fs.ExecAsync("entities/light/kitchen", "./turn_on", null, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(1);
        exec.Stderr.ShouldBe("boom");
    }

    [Fact]
    public async Task ExecAsync_HonorsTimeout_ReturnsTimedOut()
    {
        var client = new BlockingHaClient
        {
            States = { Entity("light.kitchen", "off", ("friendly_name", JsonValue.Create("Kitchen"))) },
            Services = { Service("light", "turn_on", AnyEntityTarget()) }
        };
        var fs = new HaFileSystem(new HaCatalogProvider(() => client, new FakeTimeProvider()), () => client);

        var result = await fs.ExecAsync("entities/light/kitchen_(kitchen)", "./turn_on", 1, CancellationToken.None);

        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.TimedOut.ShouldBeTrue();
        exec.ExitCode.ShouldBe(124); // GNU `timeout` convention
    }

    [Fact]
    public async Task ExecAsync_UnknownEntity_127_NoHint()
    {
        var fs = Build(out _);
        var result = await fs.ExecAsync("entities/light/ghost", "./turn_on", null, CancellationToken.None);
        var exec = result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value;
        exec.ExitCode.ShouldBe(127);
        exec.Stderr.ShouldNotContain("Did you mean");
    }

    // media_id is an object selector, so a list is a legal value and Music Assistant documents one
    // for queueing several items. The provider-uri refusal reads the field as a string, and a
    // string read of an array throws where nothing catches it: the call died before reaching the
    // house instead of playing two tracks.
    [Fact]
    public async Task Exec_PassesAListValuedMediaId_ThroughToTheService()
    {
        var client = new FakeHaClient
        {
            States = { Entity("media_player.office", "idle") },
            Services =
            {
                Service("music_assistant", "play_media", DomainTarget("media_player"),
                    ("media_id", new HaServiceField { Required = true, Selector = JsonNode.Parse("""{"object":{"multiple":true}}""") }))
            }
        };
        var fs = new HaFileSystem(new HaCatalogProvider(() => client, new FakeTimeProvider()), () => client);

        var result = await fs.ExecAsync("entities/media_player/office",
            """./music_assistant.play_media --media_id '["Track A","Track B"]'""", null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        client.LastCall!.Value.Data!["media_id"]!.AsArray().Select(n => n!.GetValue<string>())
            .ShouldBe(["Track A", "Track B"]);
    }

    [Fact]
    public async Task Exec_RoutesCrossDomainMusicAssistantService_ByQualifiedName()
    {
        // The same-domain `media_player.play_media` (-> play_media) needs a concrete
        // media_content_id; Music Assistant's `music_assistant.play_media` (-> the domain-qualified
        // music_assistant.play_media) resolves a free-text name. Both must coexist without the
        // qualified name colliding with the bare one, and exec must route to the right domain/service.
        var client = new FakeHaClient
        {
            States = { Entity("media_player.office", "idle") },
            Services =
            {
                Service("media_player", "play_media", DomainTarget("media_player"),
                    ("media_content_id", new HaServiceField { Required = true }),
                    ("media_content_type", new HaServiceField { Required = true })),
                Service("music_assistant", "play_media", DomainTarget("media_player"),
                    ("media_id", new HaServiceField { Required = true, Selector = JsonNode.Parse("""{"object":{"multiple":false}}""") }))
            }
        };
        var fs = new HaFileSystem(new HaCatalogProvider(() => client, new FakeTimeProvider()), () => client);

        var result = await fs.ExecAsync("entities/media_player/office",
            "./music_assistant.play_media --media_id \"miles davis\"", null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        client.LastCall!.Value.Domain.ShouldBe("music_assistant");
        client.LastCall.Value.Service.ShouldBe("play_media");
        client.LastCall.Value.EntityId.ShouldBe("media_player.office");
        client.LastCall.Value.Data!["media_id"]!.GetValue<string>().ShouldBe("miles davis");
    }

    [Fact]
    public async Task Exec_MediaSeekToZero_SendsOneSecond()
    {
        // Music Assistant's play_index treats `seek_position` 0 as "no seek requested" and silently
        // substitutes the item's stored resume point, so seeking a podcast episode to 0 lands where
        // the listener already was. 1 second is truthy there and inaudible here.
        var fs = BuildSeekable(out var client);

        var result = await fs.ExecAsync("entities/media_player/office",
            "./media_seek --seek_position 0", null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        client.LastCall!.Value.Data!["seek_position"]!.GetValue<double>().ShouldBe(1);
    }

    [Fact]
    public async Task Exec_MediaSeekToNonZero_SendsPositionUnchanged()
    {
        var fs = BuildSeekable(out var client);

        var result = await fs.ExecAsync("entities/media_player/office",
            "./media_seek --seek_position 42.5", null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        client.LastCall!.Value.Data!["seek_position"]!.GetValue<double>().ShouldBe(42.5);
    }

    [Fact]
    public async Task Exec_ZeroOnAnotherService_SendsZeroUnchanged()
    {
        var fs = Build(out var client);

        var result = await fs.ExecAsync("entities/light/kitchen",
            "./turn_on --brightness_pct 0", null, CancellationToken.None);

        result.ShouldBeOfType<FsResult<FsExecResult>.Ok>().Value.ExitCode.ShouldBe(0);
        client.LastCall!.Value.Data!["brightness_pct"]!.GetValue<double>().ShouldBe(0);
    }

    private static HaFileSystem BuildSeekable(out FakeHaClient client)
    {
        client = new FakeHaClient
        {
            States = { Entity("media_player.office", "playing") },
            Services =
            {
                Service("media_player", "media_seek", DomainTarget("media_player"),
                    ("seek_position", new HaServiceField
                    {
                        Required = true,
                        Selector = JsonNode.Parse("""{"number":{"min":0,"max":9223372036854775807}}""")
                    }))
            }
        };
        var local = client;
        return new HaFileSystem(new HaCatalogProvider(() => local, new FakeTimeProvider()), () => local);
    }

    private sealed class BlockingHaClient : FakeHaClient
    {
        public override async Task<HaServiceCallResult> CallServiceAsync(
            string domain, string service, string? entityId,
            IReadOnlyDictionary<string, JsonNode?>? data, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HaServiceCallResult { ChangedEntities = [] };
        }
    }
}
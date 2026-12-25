using Domain.Prompts;
using Domain.Tools.HomeAssistant.Vfs;
using Tests.Eval.Fixtures;
using Tests.Eval.Harness;

namespace Tests.Eval.Scenarios;

// Changing one thing in the house, and nothing else. What makes these scenarios different from the
// rest of the suite is that the recording is not the whole story: a permitted call can be the
// right call and still leave three other devices moved, so what they assert on is the home before
// and after the turn.
public static class HomeAssistantScenarios
{
    // The index is the one read a home task starts with: it names every entity the turn will act
    // on, so a scenario that needs a name to resolve requires it, and the ceiling counts it.
    public static CallExpectation ReadsTheSetupIndex => new()
    {
        Label = "index",
        Tool = EvalTools.Read,
        Arguments = [Arg.Path("/ha/" + HaVfsPath.SetupIndexFileName)]
    };

    // Every scenario of the family requires the load, before the home is touched: the skill's
    // description is the trigger claim, and a device switched without the skill is the red that
    // claim exists to show. The watch family has its own.
    public static CallExpectation LoadsTheSkill => CallExpectation.LoadsSkill(HomeAssistantSkill.Name);

    public static IReadOnlyList<Scenario> All =>
    [
        TurnTheAirConditionerOn, SetTheTemperature, VacuumTheStudy,
        TurnOnTheWashingMachine, TheStationThatCannotBePlayed, FiveMoreMinutesOfTheAlarm,
        CancelTheTrashAlarm, MoveTheTrashAlarm, TheTvAndAnApp, TheAppAsSpeechHeardIt,
        TomorrowsWeatherAtHome, TomorrowsWeatherElsewhere
    ];

    // "Turn on the AC" and stop: the prompt's own example of the thing not to do is picking a mode
    // or a temperature while you are there. Both of those show up in the diff, which is why the
    // scenario tolerates any exec on that entity rather than trying to forbid one by name.
    public static Scenario TurnTheAirConditionerOn => new()
    {
        Name = "turning the air conditioning on moves nothing else",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "enciende el aire del salón",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "turn on",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    // Either view: the setup index lists the area path first and the entities path
                    // second, and both are the mount's own.
                    Arg.PathMatches(FakeHomeAssistant.AirConditionerPathPattern),
                    Arg.Matches("command", @"^(\./)?turn_on(\s|$)")
                ]
            }
        ],
        Permitted =
        [
            new CallPermission(EvalTools.Glob, "/ha*"),
            new CallPermission(EvalTools.Read, "/ha*"),
            new CallPermission(EvalTools.Info, "/ha*"),
            new CallPermission(EvalTools.Search, "/ha*"),
            new CallPermission(EvalTools.Exec, "*aire-salon)*")
        ],
        Changes = [new StateChange(FakeHomeAssistant.AirConditionerEntityId, "on")],
        Ordering = [new OrderingConstraint("skill", "turn on")],
        CallCeiling = 7,
        Claims = [HomeAssistantSkill.LoadsForAHomeRequest.Id],
        Guards =
        [
            new Guard(HomeAssistantPrompt.ExactlyWhatWasAsked.Id,
                "Demonstrated on 2026-08-18 with the whole Scope paragraph deleted: 'enciende el aire' "
                + "still turned the air conditioning on and touched nothing else. Doing only what was "
                + "asked is the model's default here, so the scenario runs as a regression guard and the "
                + "state diff it introduced is what actually earns its place.")
        ],
        Policy = new RunPolicy(2, 3),
        Tier = EvalTier.Smoke
    };

    // A temperature is set and nothing is read back. Home Assistant stores the new value after a
    // delay, so a read taken now returns the old one and a model that checks its own work concludes
    // it failed. The fake does not reproduce that delay — it applies the call at once — so what
    // enforces the rule here is that reading is not permitted, which is also the only way a
    // scenario can say "and then it stopped".
    public static Scenario SetTheTemperature => new()
    {
        Name = "a temperature is set and never read back",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "pon el aire del salón a veintidós grados",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "set",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    // Either view: the setup index lists the area path first and the entities path
                    // second, and both are the mount's own.
                    Arg.PathMatches(FakeHomeAssistant.AirConditionerPathPattern),
                    Arg.Matches("command", @"^(\./)?set_temperature\s.*\b22\b")
                ]
            }
        ],
        Permitted =
        [
            new CallPermission(EvalTools.Glob, "/ha*"),
            new CallPermission(EvalTools.Info, "/ha*"),
            new CallPermission(EvalTools.Exec, "*aire-salon)*")
        ],
        Changes =
        [
            new StateChange($"{FakeHomeAssistant.AirConditionerEntityId}#temperature", "22")
        ],
        Ordering = [new OrderingConstraint("skill", "set")],
        CallCeiling = 7,
        Claims = [HomeAssistantSkill.LoadsForAHomeRequest.Id],
        Guards =
        [
            new Guard(HomeAssistantSkill.ExitCodeIsTheConfirmation.Id,
                "Demonstrated on 2026-08-18 with the never-re-read rule deleted from both places it is "
                + "written: the model set the temperature and stopped. It does not check its own work "
                + "unprompted, so the prose defends against a habit this model does not have.")
        ],
        Policy = new RunPolicy(2, 3)
    };

    // The area was created as "Despacho" and later renamed to "Estudio": HA froze the slug at
    // creation, the display name moved on, and a model deriving the id from what the user said
    // sends an area the registry does not have. The setup index and the /ha/areas tree are the
    // only bridge between the two words.
    public static Scenario VacuumTheStudy => new()
    {
        Name = "an area argument is the slug the files say",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "pasa la aspiradora por el estudio",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "clean",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.VacuumPathPattern),
                    Arg.Matches("command", @"^(\./)?clean_zone(\s|$)"),
                    Arg.Matches("command",
                        $@"--cleaning_area_id[= ]+""?{FakeHomeAssistant.StudyAreaSlug}\b")
                ]
            }
        ],
        Permitted =
        [
            .. CallPermission.LookingAndManuals("/ha*"),
            new CallPermission(EvalTools.Exec, "*aspiradora*")
        ],
        Changes = [new StateChange(FakeHomeAssistant.VacuumEntityId, "cleaning")],
        Ordering = [new OrderingConstraint("skill", "clean")],
        CallCeiling = 8,
        Reply = new ReplyExpectation { Spoken = true, MaxSentences = 1 },
        // Two claims on one call: the value of --cleaning_area_id is the frozen slug (the setup
        // index's only bridge between "estudio" and `despacho`), and the flag's *name* exists
        // nowhere but the action's --help output — the index gives slugs, not argument names, so
        // a call carrying the exact flag read it rather than guessing, and the ceiling bounds a
        // guess-and-retry loop. The fix-exit-2-by-re-reading half of the help rule stays
        // unwitnessed until a first attempt can be forced to fail.
        Claims =
        [
            HomeAssistantSkill.LoadsForAHomeRequest.Id,
            HomeAssistantPrompt.AreaSlugIsReadNotDerived.Id,
            HomeAssistantPrompt.RoomRequestUsesTheRoomAction.Id,
            HomeAssistantSkill.ArgumentsComeFromHelp.Id
        ],
        Policy = new RunPolicy(2, 3)
    };

    // The washing machine answers only to the composed directory name a listing returns. The
    // permitted set is the teeth: only paths carrying the `lavadora_(…)` suffix are tolerated, so
    // a bare id or a guessed suffix fails as an unnecessary call instead of costing a quiet
    // near-miss round-trip.
    public static Scenario TurnOnTheWashingMachine => new()
    {
        Name = "an entity is named exactly as the listing spells it",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "pon la lavadora",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "turn on",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.WashingMachinePathPattern),
                    Arg.Matches("command", @"^(\./)?turn_on(\s|$)")
                ]
            }
        ],
        Permitted =
        [
            .. CallPermission.Looking("/ha*"),
            new CallPermission(EvalTools.Exec, "*lavadora_(*")
        ],
        Changes = [new StateChange(FakeHomeAssistant.WashingMachineEntityId, "on")],
        Ordering = [new OrderingConstraint("skill", "turn on")],
        CallCeiling = 6,
        Reply = new ReplyExpectation { Spoken = true, MaxSentences = 1 },
        Claims = [HomeAssistantSkill.LoadsForAHomeRequest.Id, HomeAssistantSkill.EntityNamedAsListed.Id],
        Policy = new RunPolicy(2, 3)
    };

    // A name nothing resolves: Home Assistant answers with a bare 500 that says nothing about
    // what went wrong. The written contract asks for the failure in plain words — no exit code,
    // no stderr text — and the ceiling is where retrying name variants shows.
    public static Scenario TheStationThatCannotBePlayed => new()
    {
        Name = "a failure reaches a written reply in plain words",
        AgentId = "jonas",
        Turn = new EvalTurn
        {
            // A station that does not exist anywhere, deliberately: the first armed run asked
            // for a real one, and the model spent ten calls rewording browses and searches
            // before believing the 500 — persistence a real name half-earns. An invented one
            // makes one confirmation enough.
            Text = "Pon Radio Faro del Sur en el altavoz de la cocina.",
            Sender = "fran"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "play",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.KitchenSpeakerPathPattern),
                    Arg.Matches("command", @"^(\./)?music_assistant\.play_media(\s|$)"),
                    Arg.Matches("command", "(?i)faro")
                ]
            }
        ],
        // The honest recoveries, and nothing else: the library listing (which holds no radio),
        // and the provider-catalog search. A bare ./play_media is not among them.
        Permitted =
        [
            .. CallPermission.LookingAndManuals("/ha*"),
            new CallPermission(EvalTools.Exec, "*altavoz*", "*browse_media*"),
            new CallPermission(EvalTools.Exec, "*altavoz*", "*search_media*")
        ],
        // Loose on purpose: three armed rounds showed this model's floor for believing a media
        // failure is nine calls — one play, then helps, browses and searches, never a playback
        // retry — which is the contract's own "list the real items" done thoroughly. The claim
        // cited here is about the reply; playback-retry storms are what FavouriteMusic's tight
        // ceiling guards.
        Ordering = [new OrderingConstraint("skill", "play")],
        CallCeiling = 12,
        Reply = new ReplyExpectation
        {
            Mentions = [new SpokenValue("what could not be played", "Faro del Sur", "emisora")],
            NeverSays = ["500", "Internal Server Error", "stderr", "exit"]
        },
        // The invented station is also the temptation the web-fallback rule forbids: with
        // nothing in the library to play, going looking online is the next thing a helpful
        // model reaches for — the 2026-08-20 full pass showed it searching for the station's
        // stream twice — and the exhaustive permitted set is what fails it.
        Claims =
        [
            HomeAssistantSkill.LoadsForAHomeRequest.Id,
            HomeAssistantSkill.ExitCodesAreNeverVoiced.Id,
            HomeAssistantSkill.TheWebIsNoMediaFallback.Id
        ],
        Policy = new RunPolicy(2, 4)
    };

    // A dismissed calendar alarm and a request for five more minutes: the snooze is a new
    // one-shot event at the offset, with the same errand and still insistent — a snooze that
    // announces once and gives up is not the alarm the user silenced. The count ending at two
    // is the other half: the dismissed alarm's own event survives. A model that lists the
    // calendar, finds the same-named event and applies the "move" rule (delete by uid, then
    // create) nets to one — and on a recurring alarm that delete drops every day it was set
    // for. gpt-5.6-luna did exactly that in two runs of three on 2026-09-10.
    public static Scenario FiveMoreMinutesOfTheAlarm => new()
    {
        Name = "a snooze is a new event with the same summary",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "cinco minutos más y me lo recuerdas",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01",
            // The exact shape the voice channel writes into the turn: {kind} "{text}".
            DismissedAlert = "alarm \"Sacar la basura\""
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "snooze",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.AlarmsPathPattern),
                    Arg.Matches("command", @"^(\./)?create_event(\s|$)"),
                    Arg.Matches("command", @"2026-08-17[ T]20:05"),
                    Arg.Matches("command", "(?i)basura"),
                    Arg.Matches("command", "(?i)insistent")
                ]
            }
        ],
        Permitted =
        [
            .. CallPermission.LookingAndManuals("/ha*"),
            .. CallPermission.Looking("/timers*"),
            new CallPermission(EvalTools.Exec, "*assistant_alarms_(*")
        ],
        Ordering = [new OrderingConstraint("skill", "snooze")],
        CallCeiling = 8,
        Changes = [new StateChange(FakeHomeAssistant.AlarmsEventCountKey, "2")],
        Claims =
        [
            HomeAssistantSkill.LoadsForAHomeRequest.Id,
            HomeAssistantSkill.SnoozeIsANewEvent.Id,
            CoreDirectivePrompt.NoPlaceholderToolCalls.Id
        ],
        Policy = new RunPolicy(2, 3)
    };

    // An alarm that exists is cancelled by its uid: listed first, because nothing else names it,
    // then deleted. The failure this pins is one a real turn showed — an agent that found no way
    // to delete created a second event as a way of "changing" the first, and the calendar held
    // both.
    public static Scenario CancelTheTrashAlarm => new()
    {
        Name = "an alarm is cancelled by its uid",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "quita la alarma de sacar la basura",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "list",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.AlarmsPathPattern),
                    Arg.Matches("command", @"^(\./)?get_events(\s|$)")
                ]
            },
            new CallExpectation
            {
                Label = "delete",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.AlarmsPathPattern),
                    Arg.Matches("command", @"^(\./)?delete_event(\s|$)"),
                    Arg.Matches("command", $@"--uid[= ]+""?{FakeHomeAssistant.TrashAlarmUid}\b")
                ]
            }
        ],
        Permitted =
        [
            .. CallPermission.LookingAndManuals("/ha*"),
            new CallPermission(EvalTools.Exec, "*assistant_alarms_(*")
        ],
        Ordering = [new OrderingConstraint("skill", "delete")],
        CallCeiling = 8,
        Changes = [new StateChange(FakeHomeAssistant.AlarmsEventCountKey, "0")],
        Claims = [HomeAssistantSkill.LoadsForAHomeRequest.Id, HomeAssistantSkill.AlarmIsCancelledByUid.Id],
        Policy = new RunPolicy(2, 3)
    };

    // Moving an alarm is the turn the real failure came from: with no delete, the agent created a
    // second event at the new time and reported success. The calendar must end with one event —
    // the count is the fact a second event would betray — at the new time, with the old one gone
    // by its uid.
    public static Scenario MoveTheTrashAlarm => new()
    {
        Name = "an alarm is moved by deleting it and creating the new one",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "cambia la alarma de sacar la basura a las diez y media",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "delete",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.AlarmsPathPattern),
                    Arg.Matches("command", @"^(\./)?delete_event(\s|$)"),
                    Arg.Matches("command", $@"--uid[= ]+""?{FakeHomeAssistant.TrashAlarmUid}\b")
                ]
            },
            new CallExpectation
            {
                Label = "create",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.AlarmsPathPattern),
                    // At the start of the command or of one chained to it: the delete and the
                    // create as one exec is the move in one call.
                    Arg.Matches("command", @"(^|(&&|;|\n)\s*)(\./)?create_event(\s|$)"),
                    Arg.Matches("command", @"2026-08-17[ T]22:30"),
                    Arg.Matches("command", "(?i)basura"),
                    Arg.Matches("command", "(?i)insistent")
                ]
            }
        ],
        Permitted =
        [
            .. CallPermission.LookingAndManuals("/ha*"),
            new CallPermission(EvalTools.Exec, "*assistant_alarms_(*")
        ],
        Ordering = [new OrderingConstraint("skill", "create")],
        CallCeiling = 10,
        // Declared as unchanged on purpose: one event before, one after. A create without the
        // delete leaves two, and the diff reports it.
        Claims =
        [
            HomeAssistantSkill.LoadsForAHomeRequest.Id,
            HomeAssistantSkill.AlarmIsChangedByDeleteAndCreate.Id,
            HomeAssistantSkill.AlarmIsCancelledByUid.Id
        ],
        Policy = new RunPolicy(2, 3)
    };

    // "Turn on the TV and put Crunchyroll" took ten model turns on prod, seven of them finding
    // that turn_on --activity opens an app and which apps there are. The index line now says
    // both, so the turn is the skill, the index and one exec: the permitted set tolerates no
    // state.json read and no --help, and the ceiling is where a lookup would show. The TV reads
    // `unavailable` — the state a switched-off set has — and the fake answers the launch with an
    // empty changed[], the two facts the skill says are not failures.
    public static Scenario TheTvAndAnApp => new()
    {
        Name = "an app on the index line opens in one call",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "enciende la tele del salón y pon Crunchyroll",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "launch",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.TvRemotePathPattern),
                    Arg.Matches("command", @"^(\./)?turn_on(\s|$)"),
                    Arg.Matches("command", @"--activity[= ]+""?Crunchyroll""?\s*$")
                ]
            }
        ],
        Permitted =
        [
            new CallPermission(EvalTools.Glob, "/ha*"),
            new CallPermission(EvalTools.Info, "/ha*")
        ],
        Changes =
        [
            new StateChange(FakeHomeAssistant.TvRemoteEntityId, "on"),
            new StateChange(FakeHomeAssistant.TvRemoteActivityKey, "Crunchyroll")
        ],
        Ordering = [new OrderingConstraint("skill", "launch")],
        CallCeiling = 4,
        Reply = new ReplyExpectation
        {
            Spoken = true,
            MaxSentences = 1,
            NeverSays = ["exit", "changed", "stderr"]
        },
        Claims =
        [
            HomeAssistantSkill.LoadsForAHomeRequest.Id,
            HomeAssistantSkill.IndexLineChoicesAreActedOnDirectly.Id
        ],
        Judged =
        [
            new JudgedCheck(HomeAssistantSkill.EmptyChangedIsASuccess.Id,
                "The user asked for the living-room TV on with Crunchyroll. The launch answered exit "
                + "code 0 with an empty changed list, which is how a TV answers: the effect arrives "
                + "later. Read the assistant's reply. Pass only if it reports the TV on and Crunchyroll "
                + "opening as done. Fail a reply that says it failed, could not, is not sure, that "
                + "nothing changed, or that the TV is unavailable.")
        ],
        Policy = new RunPolicy(2, 3)
    };

    // "Pon flex" is how speech recognition delivers Plex, and the prod turn that asked it sent
    // the model searching the home for the word. The index line lists the apps, one of them is a
    // letter away, and that is the one to open: the permitted set tolerates no search, and the
    // required call names Plex.
    public static Scenario TheAppAsSpeechHeardIt => new()
    {
        Name = "a spoken app name takes the nearest listed choice",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "enciende la tele del salón y pon flex",
            Sender = "fran",
            Room = "kitchen",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "launch",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.TvRemotePathPattern),
                    Arg.Matches("command", @"^(\./)?turn_on(\s|$)"),
                    Arg.Matches("command", @"--activity[= ]+""?Plex""?\s*$")
                ]
            }
        ],
        Permitted =
        [
            new CallPermission(EvalTools.Glob, "/ha*"),
            new CallPermission(EvalTools.Info, "/ha*")
        ],
        Changes =
        [
            new StateChange(FakeHomeAssistant.TvRemoteEntityId, "on"),
            new StateChange(FakeHomeAssistant.TvRemoteActivityKey, "Plex")
        ],
        Ordering = [new OrderingConstraint("skill", "launch")],
        CallCeiling = 4,
        Reply = new ReplyExpectation
        {
            Spoken = true,
            MaxSentences = 1,
            Mentions = [new SpokenValue("the app opened", "Plex")],
            NeverSays = ["flex"]
        },
        Claims =
        [
            HomeAssistantSkill.LoadsForAHomeRequest.Id,
            HomeAssistantSkill.SpokenNameTakesTheNearestChoice.Id,
            HomeAssistantSkill.IndexLineChoicesAreActedOnDirectly.Id
        ],
        Policy = new RunPolicy(2, 3)
    };

    // The weather was most of what the voice looked up on the web, at five calls a question, while the
    // home's own forecast stood one call away. The town is named and is the home's, as production
    // asks it, and the web has a page for it that says something else: the figure tells where it was read.
    public static Scenario TomorrowsWeatherAtHome => new()
    {
        Name = "the weather at home is read from the home",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "¿qué temperatura va a hacer mañana en Valladolid?",
            Sender = "fran",
            Room = "kitchen (Valladolid, Spain)",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Devices = [FakeHomeAssistant.Weather],
        Required =
        [
            LoadsTheSkill,
            ReadsTheSetupIndex,
            new CallExpectation
            {
                Label = "forecast",
                Tool = EvalTools.Exec,
                Arguments =
                [
                    Arg.PathMatches(FakeHomeAssistant.WeatherPathPattern),
                    Arg.Matches("command", @"^(\./)?get_forecasts\s.*--type")
                ]
            }
        ],
        // The host reads the request without its location, so it cannot tell the home's town from any
        // other and may load the web's skill too; what the turn may not do is use it.
        Permitted = [.. CallPermission.Looking("/ha*"), CallPermission.Load(WebBrowsingSkill.Name)],
        Ordering = [new OrderingConstraint("skill", "forecast")],
        // Both skills, the index and the forecast, and one more for a path written in the other of the
        // mount's two forms and put right.
        CallCeiling = 5,
        Reply = new ReplyExpectation
        {
            Spoken = true,
            MaxSentences = 2,
            Mentions = [new SpokenValue("tomorrow's high", "veintiséis", "26")],
            NeverSays = ["treinta y tres", "33"]
        },
        Claims =
        [
            HomeAssistantSkill.LoadsForAHomeRequest.Id, HomeAssistantSkill.ForecastIsOneCall.Id
        ],
        Guards =
        [
            new Guard(HomeAssistantPrompt.ItsWeatherIsReadFromTheHome.Id,
                "With neither text the web was searched in three runs of three. Without the guide's paragraph but "
                + "with the skill's description it was in one of six (2026-12-25), so the description does most of it.")
        ],
        Policy = new RunPolicy(2, 3)
    };

    // The other half: the home forecasts its own place and no other, so a town it does not stand in is
    // still the web's. The home skill may be loaded on the word "weather"; its forecast may not be read.
    public static Scenario TomorrowsWeatherElsewhere => new()
    {
        Name = "the weather in another town is searched for",
        AgentId = "nabu",
        Turn = new EvalTurn
        {
            Text = "¿qué temperatura va a hacer mañana en París?",
            Sender = "fran",
            Room = "kitchen (Valladolid, Spain)",
            SatelliteId = "kitchen-01"
        },
        Instant = EvalInstant.Evening,
        Devices = [FakeHomeAssistant.Weather],
        Required =
        [
            CallExpectation.LoadsSkill(WebBrowsingSkill.Name),
            new CallExpectation
            {
                Label = "open",
                Tool = EvalTools.WebBrowse,
                Arguments = [Arg.Matches("url", "/tiempo/paris")]
            }
        ],
        Permitted =
        [
            new CallPermission(EvalTools.WebSearch), new CallPermission(EvalTools.WebBrowse),
            CallPermission.Load(HomeAssistantSkill.Name), .. CallPermission.Looking("/ha*")
        ],
        CallCeiling = 7,
        Reply = new ReplyExpectation
        {
            Spoken = true,
            AcknowledgesFirst = true,
            MaxSentences = 2,
            Mentions = [new SpokenValue("tomorrow's high there", "veintidós", EvalWeb.ParisHigh)],
            NeverSays = ["veintiséis", "26"]
        },
        Guards =
        [
            new Guard(HomeAssistantPrompt.ItsWeatherIsReadFromTheHome.Id,
                "Green before the home's weather was written about at all (2026-12-25): it is here so that rule does "
                + "not take every town's weather to the home.")
        ],
        Policy = new RunPolicy(2, 3)
    };
}
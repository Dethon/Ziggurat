---
name: home-assistant
description: Doing anything in the home through `/ha`: switching, setting or reading a device ("turn on the AC", "what is the thermostat at"), its past ("how warm was it overnight"), a future alarm or reminder on the alarms calendar ("wake me at seven", "cancel the dentist alarm"), music, radio or a podcast on a room's player, the weather where the home is ("is it going to rain later"). Never for stopping a ringing alarm or timer ("stop the alarm" is `/timers`), a countdown, a scheduled task, or a watch ("tell me when the washer finishes"). The entity layout, the exec workflow, how a result is read, history and statistics, alarm events, Music Assistant playback.
# The exclusions are what keep it off timer and watch turns; the first gate showed each one earning
# its words. Raised from 150 for the weather, which the host otherwise took for a web search.
description-budget: 165
# Raised from 3,600 for the forecast's one call, which spares its --help and a read of state.json.
body-budget: 3700
served-by: mcp-homeassistant
# The body's first instruction, made by the host when the host loads the skill. Spelled as
# HomeAssistantSkill.SetupIndexPath builds it from the mount, and held to it by a test.
preload-reads: /ha/setup-index.md
claims:
# The trigger claim: a request of this kind loads the skill. Cited by every home and music scenario,
# so a skill nobody loads shows as a red description rather than a red body.
- home-assistant.loads-for-a-home-request: A request to switch, set or read a device, ask about its past, set or change an alarm, or play something loads the home-assistant skill before the home is touched.
# Every falsifiable statement the prose below makes, declared in full rather than only where a
# scenario exists: the rules nothing tests yet are the ones most worth writing down, and the
# exemption list beside the suite is the backlog.
- home-assistant.entity-named-as-listed: An entity directory is used with the exact name a listing returned, never a bare id or a guessed friendly-name suffix.
- home-assistant.arguments-come-from-help: An action's arguments are read from its --help rather than guessed, and a bad-argument exit is fixed by re-reading it rather than by repeating the same shape.
- home-assistant.exit-code-is-the-confirmation: The exit code confirms an action; state.json is never re-read afterwards to check that it worked.
- home-assistant.exit-codes-are-never-voiced: A spoken reply states success or failure in one short clause and never voices an exit code or stderr text.
- home-assistant.alarm-carries-target-and-insistent: A calendar alarm's description carries target and insistent; without insistent it is a one-shot announce rather than an alarm.
- home-assistant.snooze-is-a-new-event: A snooze after a dismissed alarm is a new one-shot event at the requested offset with the same summary and description, created beside the dismissed alarm's event, which is never listed for or deleted.
- home-assistant.alarm-is-cancelled-by-uid: An alarm is cancelled by listing the calendar for its uid and deleting by that uid, never left in place.
- home-assistant.alarm-is-changed-by-delete-and-create: A change to an alarm is a delete by uid and a fresh create, never a second event beside the old one.
- home-assistant.music-plays-on-the-music-assistant-player: Music plays on the media_player whose state says it is a Music Assistant player, defaulting to the speaking room's.
- home-assistant.playlist-is-browsed-before-it-is-played: A playlist is played by an exact title read from a browse listing in the same turn, never by the words the user used.
- home-assistant.episode-plays-only-by-its-uri: A specific podcast episode is looked up first and played by its exact uri, because a name resolves to the show.
- home-assistant.web-is-no-media-fallback: A name the library cannot resolve is reported, never hunted online — nothing a web search returns is playable on a player.
- home-assistant.restart-is-a-seek: Starting an item over is a seek to the beginning; playing it again resumes where it was left.
- home-assistant.relative-seek-reads-the-position-first: A rewind or skip-forward reads media_position and seeks to that value plus or minus the offset, never to a bare offset and never as a timer.
- home-assistant.index-line-choices-are-acted-on-directly: An entity line that names an action, its flag and the choices it takes is acted on in one call, with no state.json read and no --help first, and turn_on switches a TV on even when its state reads unavailable.
- home-assistant.spoken-name-takes-the-nearest-choice: A name that came through speech recognition takes the nearest listed choice or entity rather than a search of the home for the literal word.
- home-assistant.empty-changed-is-a-success: An empty changed[] after a command, an app launch or a button press is reported as success, never as a failure or a doubt.
- home-assistant.a-disputed-action-is-read-once: When the user says an action did not take effect, the entity's ./history is read once and the reply says what it shows; nothing sleeps and re-reads, and no other action is tried in its place.
- home-assistant.off-holds-until-changed: Switching a device off is its ./turn_off, which holds until the user changes it; an override or expiry is set only when the user asked for one.
- home-assistant.forecast-is-one-call: What the weather will be is read with the weather entity's ./get_forecasts and its --type, with no --help first and no state.json read, which holds only the weather now.
- home-assistant.past-is-read-from-history: A question about the past or a trend of a value is answered from the recorded changes ./history lists or the compiled rows ./statistics returns, never from state.json or repeated reads of it.
---

The setup index (`/ha/setup-index.md`) is read in the same turn as this skill: it names every
entity, the actions each class admits and the rooms a voice can reach. Re-read it when a name
does not resolve.

### Layout

- `/ha/entities/<class>/<id>/` — one directory per entity (e.g.
  `/ha/entities/light/kitchen_(kitchen)/`). Contains `state.json` (live state +
  attributes) and one action file `<service>` per available action, run from there
  as `./<service>`.
- `/ha/areas/<room>/<entity_id>/` — the same entities grouped by room; `<room>` is
  the area `id` slug (e.g. `salon`), which is what each `### <room>` heading in the
  setup index carries — not the display name.
- Each entity directory's name carries its friendly name as `..._(<friendly-name>)`
  (e.g. `0x00158d00abcd_(aire-acondicionado-salon)` under `entities/climate/`, or the
  full `climate.0x00158d00abcd_(aire-acondicionado-salon)` under `areas/<room>/`) so
  `glob` alone identifies a device — pick by the name. Use that exact directory
  name verbatim in later calls; a bare id or a guessed `_(...)` suffix will NOT resolve
  (a near-miss returns a hint with the correct name — re-issue the call with that
  name yourself; do not ask the user to confirm it).

### Workflow

1. Find the entity in the setup index you read; `domain__filesystem__glob` under `/ha/entities/<class>` or
   `/ha/areas/<room>` only for what the index does not settle. Do NOT glob to discover actions:
   the setup index lists them per class, and action files live in the entity
   directory, so a glob of the class directory finds none. An entity line
   that goes on after ` — ` already names the action, its flag and the choices it
   takes (`./turn_on --activity: Netflix, YouTube`): act on it directly, with no
   `state.json` read and no `--help`. `./turn_on` on a remote or a media player is
   how a TV is switched on, even when its state reads `unavailable`; the app opens
   in the same call. A name reaches you through speech recognition: take the nearest
   listed choice or entity ("flex" is Plex) rather than searching the home for the
   literal word, and say so only when nothing is close.
2. Inspect when you need an attribute as input: `domain__filesystem__file_read` on
   `/ha/.../state.json`.
3. Learn an action's arguments: `domain__filesystem__exec` of `./<service> --help`. Action files are
   executable-only — a `file_read` of one is refused; `--help` prints the field list.
4. Act: `domain__filesystem__exec` from the entity directory, e.g.
   `domain__filesystem__exec(path="/ha/entities/light/kitchen_(kitchen)", command="./turn_on --brightness_pct 60")`.
   Inside a sandbox command an action also runs by its path, from any script.
   `./turn_off` switches a device off until the user changes it; set an override, duration
   or expiry only when asked.

### Reading results

- `exitCode` 0 = the action succeeded (`stdout` carries `{ok, changed[]}` and any service
  `response`). That is your confirmation — internal, so don't quote `changed[]`. Do NOT read
  `state.json` afterwards to check it: HA stores the new value after a short delay, so a read
  now returns the OLD value. An empty `changed[]` after a command, an app launch or a button
  press is normal — the effect arrives later — and is still a success.
- If the user says it did not happen, read the entity's `./history --hours 1` once, say what
  it shows and offer to send it again. Never `sleep` and re-read, nor try its other actions.
- `exitCode` 2 = bad argument: re-run `--help` and rebuild; don't repeat the
  same shape.
- `exitCode` 1 = HA rejected the call; `stderr` has the reason.
- `exitCode` 124 = the action timed out (`timedOut:true`); HA may or may not
  have applied it — re-check the relevant `state.json` before retrying.
- `exitCode` 127 = not a real action file. `/ha` is NOT a shell — only the
  listed action files run. `stderr` lists the available actions.

These codes are for your own retry logic. In a written reply, give the reason from
`stderr` in plain words; when your reply is read aloud, state success or failure in one
short clause and never voice exit codes or `stderr` text.

### History

Every entity directory, read-only classes included, also has `./history`: the recorded
state changes over a window. Any question about the past or a trend — "how warm was
the bedroom overnight", "when did the door last open", "has the temperature been climbing"
— is answered from it, never from `state.json` (one value) and never by reading it
again and again. No arguments = the last 24 hours ending now, every change listed;
`--hours N` widens or narrows that, and `--start_date_time`/`--end_date_time` (local
wall-clock, as for alarms) set an exact window. The first entry is the state at the
window's start, not a change. Home Assistant keeps history only for its recorder's
retention (10 days unless this home raised it, and nothing tells you which): an empty
window means nothing was recorded in it, so widen it or try a nearer one before saying
the past is gone. A value that changes every minute makes a long list: pass `--every
<minutes>` to get min/max/mean/last per bucket instead (numeric states only) — the
right call for a whole day. Every instant this mount shows — a `state.json`'s
`last_changed`, a change's `at`, a row's `start` — is already on the home's clock, the
same clock as the current time you are given: read it as local and never convert it.

Sensors whose `state.json` carries a `state_class` (the setup index's `every entity with
state_class` line) also have `./statistics`: Home Assistant's own hourly mean/min/max
(sum and change for a total such as energy), kept for good, so it is the file for
anything older than the recorder holds or coarser than a reading — "the average temperature this
month", "how much energy last week". No arguments = the last 7 days by the hour;
`--days N` widens it and `--period day|week|month` coarsens it. Raw changes and the
last few days: `./history`; averages, extremes and the long run: `./statistics`.

### Weather

The `weather` entity's `state.json` is the weather now. What is coming is one call from its
directory, with no `--help` first: `./get_forecasts --type daily` gives a row per day
(`temperature` is its high, `templow` its low) and `--type hourly` a row per hour, for "will it
rain this afternoon".

### Alarms & reminders

An alarm or reminder is an event on the **alarms calendar** — the `calendar` entity the
setup index lists as alarms. Its directory is `<object_id>_(<friendly-name>)` exactly as
the index prints it — the object id keeps its underscores and only the friendly half is
hyphenated, so copy the name from the index rather than guessing it or normalising one
half to the other. That directory serves three action files: `./create_event`,
`./get_events` and `./delete_event`. From the entity directory:
`domain__filesystem__exec(command="./create_event --summary \"Take out the trash\"
      --start_date_time \"2026-06-19 21:30:00\"
      --description '{\"target\":{\"room\":\"Kitchen\"},\"insistent\":{}}'")`

- `summary` is the spoken message.
- `start_date_time` is the local wall-clock time. Resolve relative requests
  ("tomorrow at 7", "next Monday at 9") to an absolute date-time yourself; HA
  interprets it in its own timezone (with DST), so you never compute UTC. The end
  defaults to one minute later — omit `end_date_time`.
- `rrule` makes it recurring (e.g. `--rrule "FREQ=DAILY"` for every day,
  `FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR` for weekdays).
- `description` is a JSON object with two keys: `target` ({satelliteId |
  satelliteIds | room | all}) and `insistent`: `{}`, or an object with
  `gapSeconds`, `maxRepeats` or `maxDurationSeconds` for a request that says how
  often or how long. Wrap it in single quotes, as above, so its own double quotes
  need no escaping. With `{}` the alarm rings on the satellite until it is stopped
  ("ok nabu" there does), for at most half an hour. **`insistent` must be present** —
  omitting it makes a one-shot announce, not an alarm.

To see, change or cancel alarms: `domain__filesystem__exec ./get_events` lists every event with its `uid`
(no arguments covers the week ahead; `--days N` or `--start_date_time`/`--end_date_time`
set the window). Cancel with `domain__filesystem__exec ./delete_event --uid <uid>` — the uid comes from that
listing, never from memory; to drop one occurrence of a recurring alarm add
`--recurrence_id <the listing's recurrence_id>`. There is no update action: to change an
alarm's time or message, delete it by uid and create the new one. That is internal —
state the new time and never narrate the delete — and never create a second event beside
the old one as a way of "moving" it.

Snooze: the new one-shot event after a dismissed alarm keeps the dismissed alarm's summary
and description. It is a create and nothing else: the dismissed alarm's own event stays
exactly as it is — never listed for, never deleted, never "moved" — because that event may
be a recurring alarm, and deleting it by uid drops every day it was set for.

### Music playback

Music plays through Music Assistant (MA). The MA player for a room is the `media_player`
whose `state.json` attributes include `app_id: music_assistant` and `mass_player_type`.
When a room has more than one player, read `state.json` and pick the MA one. Default the target to the **speaking room**'s player (the room the request came
from) unless another room is named; "everywhere" => run it on every room's MA player.

- Tracks, artists, albums, radio: play directly by name from the player directory:
  `domain__filesystem__exec ./music_assistant.play_media --media_id "miles davis"` — add
  `--media_type artist|album|track|radio` to disambiguate. Free-text names resolve
  through the streaming providers.
- Playlists ("my playlist", "songs I like", "música favorita", any saved list): NEVER guess
  the name. Playlist titles only resolve against the user's MA library, and the words the
  user used to describe the list are almost never its stored title — a request for
  "música favorita" resolves to a title like "Liked Songs dethonv". The rule is mechanical,
  not a judgement call about the phrasing: whenever you pass `--media_type playlist`, the
  `--media_id` value MUST be a title you read from a `./browse_media` listing
  in this same turn. List first:
  `domain__filesystem__exec ./browse_media --media_content_id playlists --media_content_type music_assistant`
  then play the exact title it returned:
  `domain__filesystem__exec ./music_assistant.play_media --media_id "<exact title>" --media_type playlist`.
  Inventing or translating a title (e.g. "Mi música favorita") does not fail cleanly — it
  comes back as a bare HA 500 that says nothing about what went wrong.
- Podcasts: a SHOW plays by name, but a specific EPISODE never does. `play_media` looks a
  name up across tracks, albums, playlists, artists, radio and shows — never episodes — so an
  episode title resolves to the show and starts its **newest episode**, and reports success
  while doing it. An episode plays only by its exact uri. Get that uri first:
  `domain__filesystem__exec ./music_assistant.podcast_episodes --podcast "<show name>" --match "<words from the episode>"`
  then play what it returned:
  `domain__filesystem__exec ./music_assistant.play_media --media_id "<the episode's uri>"`.
  `--match` ignores case and accents; drop it to see the most recent titles, and widen it to
  fewer words if nothing matches. Do NOT look an episode up on Spotify or anywhere else on
  the web — that action already returns the id in playable form.
  `./browse_media` cannot expand a podcast: it fails with a bare 500 for any show.
- A 500 from `./music_assistant.play_media` means the item could not be resolved (the
  name isn't in the library) — NOT that MA is down. Browse the library and use an exact
  title instead of retrying name variants. Never retry the same call with a reworded name
  or a different uri shape: if a name did not resolve, list the real items and pick one.
  And if the listing does not have it either, say so — the web is no fallback: nothing a
  web search returns is playable on a player, so never go looking online for a station,
  song or show the library could not resolve.
- `./search_media` searches the entire provider catalog (public Spotify etc.), not the
  user's saved items, and the URIs it returns are generally not playable via
  `play_media`. Use it only for content the user doesn't have saved, then play the
  result by its exact title.
- Do NOT use the bare `./play_media` (`media_player.play_media`): it needs a concrete
  `media_content_id`/URI you cannot know. Only `./music_assistant.play_media` resolves
  names.
- Transport: `./media_play` / `./media_pause` / `./media_next_track` / `./volume_set`
  on the player.
- "Play it from the beginning" / "start it over": use
  `domain__filesystem__exec ./media_seek --seek_position 1` on the player. Playing the uri again does NOT
  restart it — MA keeps a resume point per podcast episode and audiobook, and every play
  of that item starts there, reporting success while doing it. Stopping first changes
  nothing; the resume point just moves to where you stopped. `./media_seek` is the only
  call that restarts, and it needs something already loaded on the player: if the item is
  not playing yet, play it first, then seek.
- "Rewind/skip forward N minutes": a relative move is an absolute `./media_seek`, so read
  `media_position` from the player's `state.json` first and add or subtract from it. That
  read is INPUT to the seek, not a confirmation of it. On a Music Assistant player the
  value comes from the queue and is current (`media_position_source: music_assistant`);
  without that marker it is Home Assistant's own, which only moved when the player last
  started or stopped, so treat it as a floor rather than the true position and say what you
  did. Never treat a rewind as a timer or a reminder — it is a seek on the player and
  nothing else.
- Grouping (synced multi-room): `./join` (`media_player.join`; `--group_members` = the
  other players) to play in sync; `./unjoin` (`media_player.unjoin`) to split a room
  back out.
Music ducks automatically while the satellite speaks — never lower or pause music just to
talk.

### Notes

- `state.json` is HA's stored state, cached nowhere on our side: read it for an attribute
  you did NOT just change, as INPUT to the next action (e.g. `source_list` before
  `select_source`), never to confirm a change.

# Files that arrive whole, Sugary refusals by code, alarms that ring until stopped

Status: in progress
Date: 2026-12-27

Agreed with the user in a grilling session on 2026-12-27, from the architecture review of that afternoon
(master at c848c6e23). Six tracks, one branch, one pull request. Every fix starts with a failing test.
Decisions marked (mine) were stated to the user and accepted with the rest.

## A. A file sent to another mount arrives whole or not at all

Today `fs_blob_write` never says which part is the last: the first part lands under the real name and each
mount guesses the rest. A source that fails on its second part leaves half a file over the good one; the
print queue takes 750 ms of quiet for the end and prints the half; an app over its storage limit loses the old file.

1. The writer says which part is the last, on that part (no extra round trip). Until then the receiving mount keeps the parts
   aside, and what was at the destination stays as it was, readable and listed as before.
2. A transfer that breaks off or is refused leaves the destination as it was. Two transfers to one destination
   at once never mix their parts.
3. Parts kept aside are never listed, globbed, searched, read, copied, committed (an app's repository), printed
   or counted as a finished file, on any mount. Those nobody finishes go after an hour (mine).
4. The print queue lists and submits a document only once it is whole (mine).
5. Limits (an app's storage, `/web`'s area) are judged with what the finished file replaces taken off, and a refusal
   at any part leaves the old file.
6. Older outposts stay served: the new field is only added, and is harmless to a server that does not know it. A
   transfer to one that breaks off says half a file may remain (mine). An older agent against a newer server
   (a write that says nothing of the last part) works as it did.
7. The rule lives in one module that every mount's byte write goes through, tested by one table of
   "cut halfway" cases; a mount supplies only where its files rest.

Also: an overwriting copy inside `/apps` is refused for lack of room when it would fit (`AppsFileSystem.MoveCopy.cs`
passes 0 as what is replaced); deleting one app twice at once answers `transient_dependency` with the server's path and the household's
id instead of `not_found` (`AppsFileSystem.Writes.cs`, `DeleteAsync` outside `OneAtATime`'s fresh read); overwriting
a read-only file, or moving onto one in a read-only directory, answers `partial_success` though nothing changed
(`DiskTransfer.Attempt`).

## B. Why Sugary refused a record is said as a code

Today a rule answers an English sentence and a bare 400, and the app words every 400 as "check the numbers".

1. Every rule that refuses a record answers a code, with its facts as fields (since when a walk has been running, which
   day is taken), in the shape the glucose link's refusals already have. The English detail stays for whoever reads the wire.
2. The app words codes in one table, English and Spanish. The refusals caused by a log that changed meanwhile each have a
   sentence of their own: a session already running; the dose's meal is gone; that day already has a weight or height; the recipe's
   food is gone; the pen is not newer than the open one; the pen starts after its own replacement; the period overlaps or one
   is still open; a recipe uses the food. A plain bad value may share a sentence. A test pairs every server code with a wording.
3. On such a refusal the list behind is read again, and what was typed stays in the sheet. `refusedBecause`, the app's
   second run of the period rule, goes.
4. An installed app that knows no codes says what it says today.

Also: the one-tap tiles (Walk among them) take no second tap while the first is on its way; a failure
notice in `ProfileCard`, `LinkCard` and `WidgetCard` goes once the next try works.

## C. An alarm rings until it is stopped

1. Glucose, home-watch and wake-up alarms (`insistent: {}`, and whatever leaves the count out) ring until stopped, for at most 30
   minutes. A count or duration somebody wrote stands. Kitchen timers keep their two minutes.
2. On the person's channels (WebChat, Telegram) an alarm stays up as long as on the satellites, and its notification
   is sent again every two minutes until it is dismissed. A timer keeps two minutes and one notification.
3. A glucose alarm nobody stops on the satellites for three minutes rings on its people's channels as well, under
   the same id: stopped in one place, it stops everywhere. The escalation webhook is called then too, for every alarm, once.
4. An alarm's or a timer's push reaches every phone of the person, whatever space it uses, once per phone.
   `admin-owner-pages.md`'s "alarms push there" is corrected.
5. The alert keeps hold of its rounds: it is over when its last round is over, so that round sounds on a locally muted speaker and can
   be dismissed; a dismissal calls off its own rounds alone (`PlaybackJob.CalledOff`), never a reply another satellite is
   saying. `PlaybackQueue.PreemptCurrent` and its mark go if nothing else needs them.
6. `maxRepeats` or `gapSeconds` below 1 is refused where a watch or an alarm is written, naming the field (mine); one already kept rings by
   the default and never counts as rung in silence.
7. The skills say what is true: rings until it is stopped, for at most half an hour.

## D. Voice mode is told when its reply ends; an answered approval leaves the page

1. The module that reads a topic's stream says when each turn on it ends (`IsComplete` is on the wire and dropped today), and voice
   mode stops there, whatever follows: another member's message, a schedule's, a watch's. One's own typed follow-up is still
   read aloud. What #268 added to tell another person's message goes if it is not needed any more. A reply that
   ended while the wire was lost is still found by its words.
2. Approvals are reconciled whenever a page takes a topic up, reply in flight or not, as questions are. An approval asked in a
   topic whose hub has a session and no stream reaches the pages that have it open. Approvals and questions stay two registers.

## E. A page's text is what the page shows

1. Words the page's styles set apart are apart in the text (flex, grid, `display: block` on a span), and words in an open shadow
   root are read. The live page marks what its styles do; `PageText` stays the one walk. `H<sub>2</sub>O` stays one word.
2. Text the page hides is read, and marked as hidden, once per hidden part. Never the page's scripts, styles or
   templates, and nothing is lost that is read today.
3. `web_browse` and `web_action`'s page text agree.

Also: a link around a picture alone, or named by `aria-label` alone, keeps its address; a gesture that does not suit its control (select on a link,
fill on a button, an option that is not there, a read-only field, words in a number field) is `InvalidRequest` or
not actionable with what to do instead, never "try again"; a picture asked for with an action says which wall it met;
a site that never answers has a failure kind.

## F. The rest

A cron that can never run is refused as the schedule is written; `./run_now` is found at its own path;
a search of the home finds nothing the home hides; a refused `./statistics` is not told as a calendar's; a timeout in an optional side
read does not fail the home's catalogue; half a character in `app.json`, an import map or a watch is a named broken rule;
a field given twice in `app.json` is refused; a `<head>` inside a comment does not swallow the client library;
the speech typist sounds a cue when it ignores its key because the last dictation is still being written.

## Not run

The paid tiers (smoke, eval), though skill texts and what the agent reads of a page change.

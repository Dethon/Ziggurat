# 07: The check report shows the writes

**What to build:** The agent sees what each button would have done. `report.json` gains `writes`, one entry per write in each viewport: operation, path (a move's both ends), words, and either `mocked: true` or the envelope's code and message. A refused write (422 with the tools' envelope) is such an entry, not a failed request, and its console line is dropped. `AppActions.CheckSummary` gains `mocked write: …` and `refused write: <code>: <message>` lines, capped and clipped like the other lines; neither changes the exit code. During a check the client library keeps the page's write answers, in order, on a read-only `apps.writes`, so an assertion file can see what a press wrote; it is empty outside a check. See spec "The check's report".

**Blocked by:** 06

**Status:** ready-for-agent

- [ ] Real Chromium (`AppChecksTests`): a page that runs an action on load and creates a file on a click shows both as mocked entries and summary lines; nothing changed in the mount.
- [ ] A refused write appears as a `refused write` line, not a failed request, and the exit code is unchanged.
- [ ] An assertion that clicks a button and reads `apps.writes` passes when the expected write is there and fails when it is not.
- [ ] `apps.writes` is empty on the preview outside a check and on the published origin.

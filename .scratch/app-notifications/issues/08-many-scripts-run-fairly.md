# 08: Many background scripts run without holding each other up

**What to build:** However many apps and people there are, scripts start close to their time, one household's slow scripts do not delay another's, and a restart causes no burst. The real cost of a run is known before the 5-minute minimum is final. See the spec's "The timer" and "Limits".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** ready-for-agent

- [ ] Next runs for different apps and viewers are spread over their interval and stay spread after a restart.
- [ ] Runs of one app and viewer never overlap. Ticks missed while a run was long, or while the server was busy or down, are not made up.
- [ ] Runs at once are bounded for the deployment and for each household. With one household's slots full of slow scripts, another's still starts. Both bounds are tunables in the apps server's settings, and no more than 01's proven concurrency.
- [ ] A run's calls are counted and bounded, with a refusal naming the limit. The server also holds the deadline itself, so a runner that stops answering frees the slot.
- [ ] Stopping the server ends its runs and saves nothing from them.
- [ ] The cost of rebuilding a viewer's registry on each run is measured against in-process servers, with several viewers on the shortest interval. The method and figures go under Comments. If it costs too much, the minimum is raised everywhere it is stated and the user is told why.
- [ ] Tests wait on conditions and the fake clock, never on real time passing.
- [ ] The apps rules state the timer's contract.

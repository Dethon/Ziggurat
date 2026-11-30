# 08: Many background scripts take turns fairly

**What to build:** However many apps and people there are, the poller runs their scripts one at a time and in a fair order. No household's backlog all goes ahead of another's, and a restart causes no burst. How late runs start is known. The real cost of a run is known before the 5-minute minimum is final. See the spec's "The timer" and "Limits".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** ready-for-agent

- [ ] Next runs for different apps and viewers are spread over their interval and stay spread after a restart.
- [ ] Runs of one app and viewer never overlap. Ticks missed while a run was long, or while the server was busy or down, are not made up.
- [ ] Due runs are taken one at a time, with households in turn. With one household's many slow scripts due, another's due script runs after at most one more of them. A viewer and app have at most one run waiting.
- [ ] A waiting run is judged (session, access and the feature) when it starts, not when it became due. A busy answer from the runner leaves it waiting, and it does not count as a failed run.
- [ ] How late runs start is measured with a mix of quick, slow and stuck scripts, and recorded under Comments beside the worst case (10 runs in 5 minutes at the 30-second deadline). A run that starts later than its whole interval is logged with the app's id alone.
- [ ] A run's calls are counted and bounded, with a refusal naming the limit. The server also holds the deadline itself, so a runner that stops answering does not hold up the runs behind it for good.
- [ ] Stopping the server ends its runs and saves nothing from them.
- [ ] The cost of rebuilding a viewer's registry on each run is measured against in-process servers, with several viewers on the shortest interval. The method and figures go under Comments. If it costs too much, the minimum is raised everywhere it is stated and the user is told why.
- [ ] Tests wait on conditions and the fake clock, never on real time passing.
- [ ] The apps rules state the timer's contract.

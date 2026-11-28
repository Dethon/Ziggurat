# 04: Writes are bounded per session

**What to build:** A looping or broken page cannot flood the household. The apps server counts each app session's writes and refuses past `Writes:PerSessionPerMinute` (appsettings alone, a default such as 30). A check's session counts the same way. See spec "The wire".

**Blocked by:** 01

**Status:** ready-for-agent

- [ ] Past the limit, `POST /_vfs/<write>` is 429 `quota_exceeded`, naming the limit and its value, before anything is forwarded.
- [ ] Reads are not counted.
- [ ] The setting is in the apps server's `appsettings.json` and nowhere else.

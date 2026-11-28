# 10: The apps skill teaches writes

**What to build:** The building agent builds writing apps right the first time. The `apps` skill teaches `writes` and its pattern rule; the five library calls and their answers; that `./check` mocks every write (`mocked: true`, the report's `writes`, `apps.writes` for assertions) and a check's asks mock theirs; that schedules and watches a page writes fire as the viewer while an ask cannot leave one; that the author's preview writes for real; and the per-minute bound. See spec "The skill".

**Blocked by:** 02, 03, 04, 05, 06, 07, 08, 09

**Status:** ready-for-agent

- [ ] `AppsSkillTests` holds every new name the skill teaches (manifest field, library calls, answer keys, report keys, error kind) to the code, and the per-minute limit it states to the shipped setting.
- [ ] The skill stays within its token budget.

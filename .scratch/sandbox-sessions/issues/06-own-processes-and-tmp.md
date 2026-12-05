# 06 — A conversation's own processes and /tmp

Status: needs-triage
Blocked by: 04

A command sees and signals only its conversation's processes, and has a `/tmp` of its own.

Unsettled: a pid namespace lives as long as its first process and a unit lives for one exec, while a
conversation's execs overlap (parallel tools, subagents). Either a namespace per exec, or a holder
per conversation that later execs join (`setns`, which the filter refuses today). The FUSE daemon's
"the caller descends from the unit" check reads pids and `/proc`, which a new namespace changes.
Also closes what 05 leaves open: a command reaching a running sibling's workspace through
`/proc/<pid>/cwd`. Needs `CLONE_NEWPID` (and `setns` if joined) in the seccomp file and a tmpfs line in AppArmor.

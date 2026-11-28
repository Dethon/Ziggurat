# 06: A check's writes are validated no-ops

**What to build:** During `./check`, nothing a page writes happens. The agent decides from the check's call token (`CheckCallVerifier`), never from the page's word or the request body, and judges each write as it would a real one: grant, offered tool and whitelist, argument shape, and what the target must be (create: a text-authoring mount, nothing there without `overwrite`; edit: the edits apply to the file as read; remove: something is there; move: the source is there and both ends resolve; run: an action file is at the path). Then it changes nothing and answers the tool's success shape with `mocked: true` (a run: exit code 0, empty output). A write on a viewer's assertion is always real. See spec "The mock".

**Blocked by:** 02

**Status:** ready-for-agent

- [ ] Over the wire under a check token: each of the five operations answers `mocked: true` and the mount is unchanged afterwards (a schedule is not stored, a timer does not ring, the HA fake records no call).
- [ ] Under a check token, each of these is refused with the envelope a real write would get: a mocked edit whose old text does not match, a create over an existing file without `overwrite`, a remove of nothing, a run of a missing action, and a path outside the patterns.
- [ ] The same requests on a viewer's assertion write for real, the author's preview included.
- [ ] Nothing in the request the apps server forwards can turn the mock on or off.
